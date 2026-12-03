// SPDX-License-Identifier: BUSL-1.1
using System.IO.Compression;
using System.Security.Cryptography;
using Helios.Domain;
using Helios.Providers;
using Helios.Providers.Runtime;
using Helios.Providers.Runtime.Install;

namespace Helios.Tests.Integration;

internal sealed class FakeReleaseSource : IReleaseSource
{
    public List<ReleaseInfo> Releases { get; } = [];

    public Task<IReadOnlyList<ReleaseInfo>> ListReleasesAsync(string repo, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ReleaseInfo>>(Releases.ToList());
}

internal sealed class FakeDownloader : IAssetDownloader
{
    public Dictionary<Uri, byte[]> Files { get; } = [];

    public async Task<DownloadResult> DownloadAsync(Uri url, string repo, string destinationPath, long maxBytes, CancellationToken ct)
    {
        var bytes = Files[url];
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await File.WriteAllBytesAsync(destinationPath, bytes, ct);
        return new DownloadResult(Sha(bytes), bytes.Length);
    }

    public static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

internal sealed class InMemoryRecordStore : IInstallRecordStore
{
    private readonly List<InstalledProviderVersion> _records = [];

    public Task<InstalledProviderVersion?> FindAsync(string providerId, string version, string assetName, CancellationToken ct) =>
        Task.FromResult(_records.SingleOrDefault(r => r.ProviderId == providerId && r.Version == version && r.AssetName == assetName));

    public Task<IReadOnlyList<InstalledProviderVersion>> ListAsync(string providerId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<InstalledProviderVersion>>(_records.Where(r => r.ProviderId == providerId).OrderByDescending(r => r.InstalledAt).ToList());

    public Task<IReadOnlyList<InstalledProviderVersion>> ListAllAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<InstalledProviderVersion>>(_records.ToList());

    public Task AddCurrentAsync(InstalledProviderVersion record, CancellationToken ct)
    {
        foreach (var r in _records.Where(r => r.ProviderId == record.ProviderId)) r.IsCurrent = false;
        record.IsCurrent = true;
        _records.Add(record);
        return Task.CompletedTask;
    }

    public Task<bool> SetCurrentAsync(string providerId, string version, CancellationToken ct)
    {
        if (!_records.Any(r => r.ProviderId == providerId && r.Version == version)) return Task.FromResult(false);
        foreach (var r in _records.Where(r => r.ProviderId == providerId)) r.IsCurrent = r.Version == version;
        return Task.FromResult(true);
    }

    public Task<bool> SetPinnedAsync(string providerId, string version, bool pinned, CancellationToken ct)
    {
        if (!_records.Any(r => r.ProviderId == providerId && r.Version == version)) return Task.FromResult(false);
        foreach (var r in _records.Where(r => r.ProviderId == providerId)) r.IsPinned = pinned && r.Version == version;
        return Task.FromResult(true);
    }

    public Task<bool> RemoveAsync(string providerId, string version, CancellationToken ct) =>
        Task.FromResult(_records.RemoveAll(r => r.ProviderId == providerId && r.Version == version) > 0);

    public IReadOnlyList<InstalledProviderVersion> All => _records;
}

internal static class InstallTestSupport
{
    public static readonly string Platform = ProviderManifestLoader.CurrentPlatform();
    public static ProviderManifest Manifest(string digest = "github-api") => new(
        "fakeprov", "Fake provider", ProviderContract.CurrentVersion, [Platform], ["test"], "MIT",
        new ProviderSource("github-release", "test/repo", "test-*-{platform}.zip", new ProviderIntegrity(digest)));

    /// <summary>A zip holding a valid package (build.json, a WebAssembly file and a page, every file listed with its hash). The marker makes each tag different bytes.</summary>
    public static byte[] FakeProviderZip(string marker) => BundleZip(marker, tamper: false);

    /// <summary>The same package, but its page was changed after it was listed, so it no longer matches its own hash.</summary>
    public static byte[] BrokenBundleZip(string marker) => BundleZip(marker, tamper: true);

    private static byte[] BundleZip(string marker, bool tamper)
    {
        byte[] wasm = [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00];
        var page = System.Text.Encoding.UTF8.GetBytes($"<title>{marker}</title>");
        static string Hex(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var manifest = System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 1, name = "Fake provider", version = marker, license = new { id = "MIT" }, runtime = "wasm", entry = "app/index.html",
            builds = new[] { new { target = "wasm32", file = "wasm/app.wasm" } },
            files = new[]
            {
                new { path = "wasm/app.wasm", size = (long)wasm.Length, sha256 = Hex(wasm) },
                new { path = "app/index.html", size = (long)page.Length, sha256 = Hex(page) },
            },
        });

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, byte[] bytes) { using var entry = zip.CreateEntry(name).Open(); entry.Write(bytes); }
            Add("build.json", System.Text.Encoding.UTF8.GetBytes(manifest));
            Add("wasm/app.wasm", wasm);
            Add("app/index.html", tamper ? System.Text.Encoding.UTF8.GetBytes($"<title>{marker.ToUpperInvariant()}</title>") : page);
        }

        return stream.ToArray();
    }

    public static byte[] ZipWithEntry(string entryName, string content)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry(entryName).Open());
            writer.Write(content);
        }

        return stream.ToArray();
    }

    /// <summary>Adds a release whose file is <paramref name="bytes"/>. The publisher digest is that file's hash, a given hash, or none.</summary>
    public static ReleaseInfo AddRelease(
        FakeReleaseSource releases, FakeDownloader downloads, string tag, DateTimeOffset published, byte[] bytes,
        bool publisherDigest = true, string? digestOverride = null)
    {
        var name = $"test-{tag}-{Platform}.zip";
        var url = new Uri($"https://github.com/test/repo/releases/download/{tag}/{name}");
        downloads.Files[url] = bytes;
        var release = new ReleaseInfo(tag, published, false,
            [new ReleaseAsset(name, url, bytes.Length, publisherDigest ? digestOverride ?? FakeDownloader.Sha(bytes) : null)]);
        releases.Releases.RemoveAll(r => r.Tag == tag);
        releases.Releases.Add(release);
        return release;
    }
}
