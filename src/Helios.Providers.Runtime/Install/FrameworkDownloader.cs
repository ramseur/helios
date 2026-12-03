// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;

namespace Helios.Providers.Runtime.Install;

public interface IFrameworkDownloader
{
    /// <summary>Downloads one pinned file to <paramref name="destinationPath"/>, reporting bytes as they arrive, and returns its SHA-256 and size.</summary>
    Task<DownloadResult> DownloadAsync(Uri url, string destinationPath, long maxBytes, IProgress<long>? progress, CancellationToken ct);
}

/// <summary>
/// Downloads framework files only over HTTPS from the two places the Emscripten SDK is published: GitHub (the installer's tag archive)
/// and Google's build bucket (the compiler, Node and Python). Redirects are followed by hand so each hop can be checked.
/// The HttpClient must be built with automatic redirects turned off.
/// </summary>
public sealed class FrameworkDownloader(HttpClient http) : IFrameworkDownloader
{
    private const int MaxRedirects = 5;
    public const string BuildsPrefix = "/webassembly/emscripten-releases-builds/";

    public static bool IsAllowedStart(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps
        && ((url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                && url.AbsolutePath.StartsWith("/emscripten-core/emsdk/archive/refs/tags/", StringComparison.Ordinal))
            || (url.Host.Equals("storage.googleapis.com", StringComparison.OrdinalIgnoreCase)
                && url.AbsolutePath.StartsWith(BuildsPrefix, StringComparison.Ordinal)));

    public static bool IsAllowedRedirect(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps
        && (url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || url.Host.Equals("codeload.github.com", StringComparison.OrdinalIgnoreCase)
            || url.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || url.Host.Equals("storage.googleapis.com", StringComparison.OrdinalIgnoreCase));

    public async Task<DownloadResult> DownloadAsync(Uri url, string destinationPath, long maxBytes, IProgress<long>? progress, CancellationToken ct)
    {
        if (!IsAllowedStart(url))
            throw new InstallException(InstallFailure.SourceNotAllowed, $"Refusing to download from {url.Host}: it is not a place this framework is published.");

        var current = url;
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            try
            {
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    var target = response.Headers.Location is { } loc ? new Uri(current, loc) : null;
                    if (target is null || hop >= MaxRedirects || !IsAllowedRedirect(target))
                        throw new InstallException(InstallFailure.SourceNotAllowed, $"Refusing a redirect to {target?.Host ?? "an unknown address"}.");
                    current = target;
                    continue;
                }

                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
                    throw new InstallException(InstallFailure.TooLarge, "The download is larger than the size it is pinned to.");

                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long total = 0;
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var file = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > maxBytes) throw new InstallException(InstallFailure.TooLarge, "The download is larger than the size it is pinned to.");
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    progress?.Report(total);
                }

                return new DownloadResult(Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), total);
            }
            finally
            {
                response.Dispose();
            }
        }
    }
}
