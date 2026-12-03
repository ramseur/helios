// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Providers.Runtime.Install;

public sealed record DownloadResult(string Sha256, long Size);

public interface IAssetDownloader
{
    /// <summary>Downloads a release file to <paramref name="destinationPath"/> and returns its SHA-256 and size.</summary>
    Task<DownloadResult> DownloadAsync(Uri url, string repo, string destinationPath, long maxBytes, CancellationToken ct);
}
