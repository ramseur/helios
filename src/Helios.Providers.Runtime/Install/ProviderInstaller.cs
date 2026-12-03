// SPDX-License-Identifier: BUSL-1.1
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Helios.Domain;

namespace Helios.Providers.Runtime.Install;

public sealed record InstallerOptions
{
    /// <summary>Where installed versions live: &lt;InstallRoot&gt;/&lt;provider id&gt;/&lt;version&gt;/.</summary>
    public required string InstallRoot { get; init; }

    /// <summary>Where downloads wait until they are verified and approved. Nothing here is ever launched.</summary>
    public required string StagingRoot { get; init; }

    /// <summary>Where frameworks (Emscripten) install. Short on purpose: their installers fail under long Windows paths. Defaults to <see cref="InstallRoot"/>.</summary>
    public string? FrameworkRoot { get; init; }

    public string Frameworks => FrameworkRoot ?? InstallRoot;

    public long MaxDownloadBytes { get; init; } = 2L * 1024 * 1024 * 1024;
    public TimeSpan PreparedLifetime { get; init; } = TimeSpan.FromMinutes(30);
}

/// <summary>A downloaded, hash-checked file waiting for the user to confirm.</summary>
public sealed record PreparedInstall(
    string PreparedId,
    string ProviderId,
    string Version,
    string AssetName,
    long Size,
    string Sha256,
    IntegrityLevel Integrity,
    bool RequiresApproval,
    IReadOnlyList<string> Warnings);

/// <summary>Holds prepared downloads between the two steps. One per host, so it is registered as a singleton.</summary>
public sealed class PreparedInstallStore
{
    internal sealed record Entry(PreparedInstall Info, ProviderManifest Manifest, string StagingDir, string ArchivePath, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    /// <summary>The details of a waiting download, or null if it is gone or expired.</summary>
    public PreparedInstall? Find(string id) => _entries.TryGetValue(id, out var e) && e.ExpiresAt > DateTimeOffset.UtcNow ? e.Info : null;

    internal void Add(Entry entry) => _entries[entry.Info.PreparedId] = entry;
    internal Entry? Peek(string id) => _entries.TryGetValue(id, out var e) ? e : null;
    internal Entry? Remove(string id) => _entries.TryRemove(id, out var e) ? e : null;
    internal IEnumerable<Entry> Expired(DateTimeOffset now) => _entries.Values.Where(e => e.ExpiresAt <= now).ToList();
}

/// <summary>
/// Installs a provider in two steps so the user can see what they are approving:
/// <see cref="PrepareAsync"/> downloads and checks the file, <see cref="CommitAsync"/> unpacks, validates the package,
/// and switches to it. See doc/plan.md (Design notes: Providers) for the integrity rules this implements.
/// </summary>
public sealed partial class ProviderInstaller(
    IReleaseSource releases,
    IAssetDownloader downloader,
    IInstallRecordStore records,
    PreparedInstallStore prepared,
    InstallerOptions options,
    TimeProvider clock)
{
    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeFolderChars();

    public async Task<PreparedInstall> PrepareAsync(ProviderManifest manifest, string platform, string? version, CancellationToken ct)
    {
        CleanExpired();

        await EnsureNotPinnedAsync(manifest.Id, "install a newer version", ct);

        if (manifest.Role == ProviderRoles.Framework)
            throw new InstallException(InstallFailure.UnsupportedSource, $"{manifest.DisplayName} is a framework, which is installed from its own page under Providers.");
        if (manifest.Source.Type != "github-release")
            throw new InstallException(InstallFailure.UnsupportedSource, $"Source type '{manifest.Source.Type}' is not supported.");
        var digestMode = manifest.Source.Integrity?.Digest ?? "github-api";
        if (digestMode is not ("github-api" or "none"))
            throw new InstallException(InstallFailure.UnsupportedSource, $"Integrity mode '{digestMode}' is not supported.");
        if (!GitHubReleaseSource.IsValidRepo(manifest.Source.Repo))
            throw new InstallException(InstallFailure.UnsupportedSource, "The manifest's repository is not valid.");

        var all = await releases.ListReleasesAsync(manifest.Source.Repo, ct);
        var choice = AssetSelector.Select(all, manifest.Source.AssetPattern, platform, version)
            ?? throw new InstallException(InstallFailure.NotFound, (version is null
                ? "No release has a download for this platform."
                : $"Version '{version}' has no download for this platform.") + SeenFiles(all));
        var (release, asset) = choice;

        var assetName = Path.GetFileName(asset.Name);
        if (assetName.Length == 0 || assetName != asset.Name)
            throw new InstallException(InstallFailure.SourceNotAllowed, "The release file has an unsafe name.");

        var expected = digestMode == "none" ? null : asset.Sha256;
        var stagingDir = Path.Combine(options.StagingRoot, Guid.NewGuid().ToString("N"));
        var archivePath = Path.Combine(stagingDir, assetName);

        try
        {
            var download = await downloader.DownloadAsync(asset.DownloadUrl, manifest.Source.Repo, archivePath, options.MaxDownloadBytes, ct);

            if (asset.Size > 0 && download.Size != asset.Size)
                throw new InstallException(InstallFailure.IntegrityMismatch, "The downloaded file is not the size the publisher lists.");
            if (expected is not null && !string.Equals(expected, download.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InstallException(InstallFailure.IntegrityMismatch, "The downloaded file does not match the publisher's checksum, so it was discarded.");

            var level = expected is not null ? IntegrityLevel.PublisherChecksum : IntegrityLevel.FirstUse;
            var warnings = new List<string>();

            var existing = await records.FindAsync(manifest.Id, release.Tag, assetName, ct);
            if (existing is not null)
            {
                if (!string.Equals(existing.Sha256, download.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InstallException(InstallFailure.FingerprintMismatch, "This version was installed before and the file has since changed. It was discarded.");
                if (existing.Integrity == IntegrityLevel.PublisherChecksum && level == IntegrityLevel.FirstUse)
                    throw new InstallException(InstallFailure.ChecksumDropped, "This version had a publisher checksum when it was installed and doesn't now. It was discarded.");
            }
            else if (level == IntegrityLevel.FirstUse)
            {
                var earlier = await records.ListAsync(manifest.Id, ct);
                if (earlier.Any(r => r.Integrity == IntegrityLevel.PublisherChecksum))
                    warnings.Add("Earlier versions of this provider had a publisher checksum. This one doesn't.");
            }

            var info = new PreparedInstall(
                Guid.NewGuid().ToString("N"), manifest.Id, release.Tag, assetName,
                download.Size, download.Sha256, level, RequiresApproval: level == IntegrityLevel.FirstUse, warnings);
            prepared.Add(new PreparedInstallStore.Entry(info, manifest, stagingDir, archivePath, clock.GetUtcNow() + options.PreparedLifetime));
            return info;
        }
        catch
        {
            FolderCleanup.DeleteQuietly(stagingDir);
            throw;
        }
    }

    public async Task<InstalledProviderVersion> CommitAsync(string preparedId, bool approvedFirstUse, int? approvedByUserId, CancellationToken ct)
    {
        CleanExpired();
        var entry = prepared.Peek(preparedId)
            ?? throw new InstallException(InstallFailure.NotFound, "That download is no longer waiting. Start the install again.");

        // A missing approval keeps the download waiting so the user can still approve it.
        if (entry.Info.RequiresApproval && !approvedFirstUse)
            throw new InstallException(InstallFailure.ApprovalRequired, "This download has no publisher checksum. Approve this exact file to install it.");

        prepared.Remove(preparedId);
        try
        {
            // The staged file must still be the file the user was shown.
            await using (var staged = File.OpenRead(entry.ArchivePath))
            {
                var again = Convert.ToHexString(await SHA256.HashDataAsync(staged, ct)).ToLowerInvariant();
                if (again != entry.Info.Sha256)
                    throw new InstallException(InstallFailure.IntegrityMismatch, "The downloaded file changed after it was checked, so it was discarded.");
            }

            var folderName = FolderName(entry.Info.Version);
            var finalDir = Path.Combine(options.InstallRoot, FolderName(entry.Info.ProviderId), folderName);
            if (Directory.Exists(finalDir) || await records.FindAsync(entry.Info.ProviderId, entry.Info.Version, entry.Info.AssetName, ct) is not null)
                throw new InstallException(InstallFailure.AlreadyInstalled, "This version is already installed.");

            var unpacked = Path.Combine(entry.StagingDir, "unpacked");
            ArchiveExtractor.Extract(entry.ArchivePath, unpacked);
            var programRoot = ProgramRoot(unpacked);

            // Nothing is run. The package must be a valid bundle: every file listed with its hash, valid WebAssembly, no escaping paths.
            var report = Helios.Apps.BundleValidator.Validate(programRoot);
            if (!report.IsValid)
                throw new InstallException(InstallFailure.ValidationFailed, "The download is not a valid package, so it was not installed. " + report.Describe());

            Directory.CreateDirectory(Path.GetDirectoryName(finalDir)!);
            await MoveDirectoryAsync(programRoot, finalDir, ct);

            var record = new InstalledProviderVersion
            {
                ProviderId = entry.Info.ProviderId,
                Version = entry.Info.Version,
                AssetName = entry.Info.AssetName,
                Sha256 = entry.Info.Sha256,
                Integrity = entry.Info.Integrity,
                ApprovedByUserId = entry.Info.RequiresApproval ? approvedByUserId : null,
                InstalledAt = clock.GetUtcNow(),
                InstallPath = finalDir,
            };
            await records.AddCurrentAsync(record, ct);
            return record;
        }
        finally
        {
            FolderCleanup.DeleteQuietly(entry.StagingDir);
        }
    }

    public void Cancel(string preparedId)
    {
        if (prepared.Remove(preparedId) is { } entry) FolderCleanup.DeleteQuietly(entry.StagingDir);
    }

    /// <summary>Switches back to a version that is already installed. No download happens.</summary>
    public async Task SetCurrentAsync(string providerId, string version, CancellationToken ct)
    {
        var installed = (await records.ListAsync(providerId, ct)).FirstOrDefault(r => r.Version == version);
        if (installed is null || !Directory.Exists(installed.InstallPath))
            throw new InstallException(InstallFailure.NotFound, "That version isn't installed.");
        if (!installed.IsPinned) await EnsureNotPinnedAsync(providerId, "switch versions", ct);
        await records.SetCurrentAsync(providerId, version, ct);
    }

    /// <summary>Pins the current version, or unpins it. A pinned version stays current: no newer install and no switching until it is unpinned.</summary>
    public async Task SetPinnedAsync(string providerId, string version, bool pinned, CancellationToken ct)
    {
        var installed = (await records.ListAsync(providerId, ct)).FirstOrDefault(r => r.Version == version)
            ?? throw new InstallException(InstallFailure.NotFound, "That version isn't installed.");
        if (pinned && !installed.IsCurrent)
            throw new InstallException(InstallFailure.NotCurrent, "Only the current version can be pinned. Make it current first.");
        await records.SetPinnedAsync(providerId, version, pinned, ct);
    }

    /// <summary>
    /// Deletes an installed version that isn't in use: its files first, then its record. The current and the pinned version are refused.
    /// Only a folder inside Helios's own providers folder is ever deleted.
    /// </summary>
    public async Task RemoveAsync(string providerId, string version, CancellationToken ct)
    {
        var installed = (await records.ListAsync(providerId, ct)).FirstOrDefault(r => r.Version == version)
            ?? throw new InstallException(InstallFailure.NotFound, "That version isn't installed.");
        if (installed.IsCurrent) throw new InstallException(InstallFailure.InUse, "That is the current version. Make another version current first.");
        if (installed.IsPinned) throw new InstallException(InstallFailure.Pinned, "That version is pinned. Unpin it first.");

        var root = Path.GetFullPath(options.InstallRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var folder = Path.GetFullPath(installed.InstallPath);
        if (!folder.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InstallException(InstallFailure.SourceNotAllowed, "That version's files are outside Helios's providers folder, so Helios won't delete them.");

        if (Directory.Exists(folder))
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new InstallException(InstallFailure.InUse, "Couldn't delete the files. Close anything that is using them and try again.");
            }
        }

        await records.RemoveAsync(providerId, version, ct);
    }

    private async Task EnsureNotPinnedAsync(string providerId, string what, CancellationToken ct)
    {
        var pinned = (await records.ListAsync(providerId, ct)).FirstOrDefault(r => r.IsPinned);
        if (pinned is not null)
            throw new InstallException(InstallFailure.Pinned, $"{providerId} is pinned to {pinned.Version}. Unpin it first to {what}.");
    }

    private void CleanExpired()
    {
        foreach (var expired in prepared.Expired(clock.GetUtcNow()))
        {
            prepared.Remove(expired.Info.PreparedId);
            FolderCleanup.DeleteQuietly(expired.StagingDir);
        }
    }

    /// <summary>
    /// Moves a folder into place. Right after unpacking and running a new program, antivirus or the system can hold
    /// its files open for a moment, so a rename can be denied. Retry briefly, then fall back to copying.
    /// </summary>
    private static async Task MoveDirectoryAsync(string source, string destination, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true); // drop a partial move
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
            }
        }

        CopyDirectory(source, destination);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }

    /// <summary>If the archive wraps everything in one top-level folder, use that folder as the program root.</summary>
    /// <summary>Names the files the newest release does have, so a mismatch with the manifest can be fixed from the message alone.</summary>
    private static string SeenFiles(IReadOnlyList<ReleaseInfo> all)
    {
        var newest = all.Where(r => !r.IsPrerelease).OrderByDescending(r => r.PublishedAt).FirstOrDefault();
        if (newest is null || newest.Assets.Count == 0) return "";
        var names = string.Join(", ", newest.Assets.Take(6).Select(a => a.Name));
        return $" The newest release ({newest.Tag}) has: {names}.";
    }

    private static string ProgramRoot(string unpacked)
    {
        var entries = Directory.GetFileSystemEntries(unpacked);
        return entries.Length == 1 && Directory.Exists(entries[0]) ? entries[0] : unpacked;
    }

    private static string FolderName(string value)
    {
        var cleaned = UnsafeFolderChars().Replace(value, "_").TrimStart('.');
        return cleaned.Length == 0 ? "_" : cleaned;
    }

    /// <summary>Deletes a folder, retrying briefly because antivirus can hold new files open. Gives up quietly; staging is also cleared at start-up.</summary>
    

}
