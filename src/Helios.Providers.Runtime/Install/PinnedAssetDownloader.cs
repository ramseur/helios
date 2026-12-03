// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;

namespace Helios.Providers.Runtime.Install;

/// <summary>
/// Downloads only from the manifest's own repository over HTTPS. Redirects are followed by hand so each hop
/// can be checked: GitHub serves files from its own download hosts, and nothing else is accepted.
/// The HttpClient must be built with automatic redirects turned off.
/// </summary>
public sealed class PinnedAssetDownloader(HttpClient http) : IAssetDownloader
{
    private const int MaxRedirects = 5;

    public static bool IsAllowedStart(Uri url, string repo) =>
        url.Scheme == Uri.UriSchemeHttps
        && url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        && url.AbsolutePath.StartsWith($"/{repo}/releases/download/", StringComparison.OrdinalIgnoreCase);

    public static bool IsAllowedRedirect(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps
        && (url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || url.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    public async Task<DownloadResult> DownloadAsync(Uri url, string repo, string destinationPath, long maxBytes, CancellationToken ct)
    {
        if (!IsAllowedStart(url, repo))
            throw new InstallException(InstallFailure.SourceNotAllowed, $"Refusing to download from {url.Host}: it is not a release of {repo}.");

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
                    throw new InstallException(InstallFailure.TooLarge, "The download is larger than the allowed size.");

                return await SaveAsync(response, destinationPath, maxBytes, ct);
            }
            finally
            {
                response.Dispose();
            }
        }
    }

    private static async Task<DownloadResult> SaveAsync(HttpResponseMessage response, string path, long maxBytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;

        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maxBytes) throw new InstallException(InstallFailure.TooLarge, "The download is larger than the allowed size.");
            hash.AppendData(buffer, 0, read);
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
        }

        return new DownloadResult(Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), total);
    }
}
