// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Providers;
using Helios.Providers.Runtime.Install;
using static Helios.Tests.Integration.InstallTestSupport;

namespace Helios.Tests.Integration;

/// <summary>The real installer (download check, unpack, smoke test) against a fake release list and the built fake provider.</summary>
public sealed class ProviderInstallerTests : IDisposable
{
    private static readonly DateTimeOffset Day1 = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Day2 = Day1.AddDays(7);

    private readonly string _root = Directory.CreateTempSubdirectory("helios-install-").FullName;
    private readonly FakeReleaseSource _releases = new();
    private readonly FakeDownloader _downloads = new();
    private readonly InMemoryRecordStore _records = new();
    private readonly InstallerOptions _options;

    public ProviderInstallerTests()
    {
        _options = new InstallerOptions { InstallRoot = Path.Combine(_root, "providers"), StagingRoot = Path.Combine(_root, "staging") };
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private ProviderInstaller Installer() =>
        new(_releases, _downloads, _records, new PreparedInstallStore(), _options, TimeProvider.System);

    private (ProviderInstaller Installer, PreparedInstallStore Store) InstallerWithStore()
    {
        var store = new PreparedInstallStore();
        return (new ProviderInstaller(_releases, _downloads, _records, store, _options, TimeProvider.System), store);
    }

    private bool StagingIsEmpty() => !Directory.Exists(_options.StagingRoot) || Directory.GetFileSystemEntries(_options.StagingRoot).Length == 0;

    [Fact]
    public async Task Verified_install_unpacks_smoke_tests_records_and_becomes_current()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var installer = Installer();

        var prepared = await installer.PrepareAsync(Manifest(), Platform, null, default);
        Assert.Equal(IntegrityLevel.PublisherChecksum, prepared.Integrity);
        Assert.False(prepared.RequiresApproval);

        var installed = await installer.CommitAsync(prepared.PreparedId, approvedFirstUse: false, approvedByUserId: null, default);

        Assert.True(File.Exists(Path.Combine(installed.InstallPath, "build.json")));
        Assert.True(installed.IsCurrent);
        Assert.Equal(prepared.Sha256, Assert.Single(_records.All).Sha256);
        Assert.True(StagingIsEmpty());
    }

    [Fact]
    public async Task A_file_that_does_not_match_the_publisher_checksum_is_refused_and_nothing_is_left_behind()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"), digestOverride: new string('0', 64));

        var ex = await Assert.ThrowsAsync<InstallException>(() => Installer().PrepareAsync(Manifest(), Platform, null, default));

        Assert.Equal(InstallFailure.IntegrityMismatch, ex.Failure);
        Assert.True(StagingIsEmpty());
        Assert.Empty(_records.All);
        Assert.False(Directory.Exists(_options.InstallRoot));
    }

    [Fact]
    public async Task Without_a_publisher_checksum_the_install_needs_approval_and_is_recorded_as_first_use()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"), publisherDigest: false);
        var installer = Installer();

        var prepared = await installer.PrepareAsync(Manifest(), Platform, null, default);
        Assert.Equal(IntegrityLevel.FirstUse, prepared.Integrity);
        Assert.True(prepared.RequiresApproval);
        Assert.Equal(64, prepared.Sha256.Length);

        var refused = await Assert.ThrowsAsync<InstallException>(() => installer.CommitAsync(prepared.PreparedId, false, 7, default));
        Assert.Equal(InstallFailure.ApprovalRequired, refused.Failure);
        Assert.Empty(_records.All);

        // The refused attempt kept the download waiting, so approving afterwards works.
        var installed = await installer.CommitAsync(prepared.PreparedId, true, 7, default);
        Assert.Equal(IntegrityLevel.FirstUse, installed.Integrity);
        Assert.Equal(7, installed.ApprovedByUserId);
    }

    [Fact]
    public async Task A_provider_declared_as_having_no_checksum_ignores_a_digest_and_asks_for_approval()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));

        var prepared = await Installer().PrepareAsync(Manifest(digest: "none"), Platform, null, default);

        Assert.Equal(IntegrityLevel.FirstUse, prepared.Integrity);
        Assert.True(prepared.RequiresApproval);
    }

    [Fact]
    public async Task A_version_that_changes_after_it_was_installed_is_refused()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("original"));
        var installer = Installer();
        var first = await installer.PrepareAsync(Manifest(), Platform, null, default);
        await installer.CommitAsync(first.PreparedId, false, null, default);

        // Same version, re-uploaded with different contents (and a matching new digest).
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("tampered"));

        var ex = await Assert.ThrowsAsync<InstallException>(() => installer.PrepareAsync(Manifest(), Platform, "v1", default));
        Assert.Equal(InstallFailure.FingerprintMismatch, ex.Failure);
        Assert.True(StagingIsEmpty());
    }

    [Fact]
    public async Task A_version_installed_with_a_checksum_is_refused_if_the_checksum_disappears()
    {
        var bytes = FakeProviderZip("same");
        AddRelease(_releases, _downloads, "v1", Day1, bytes);
        var installer = Installer();
        await installer.CommitAsync((await installer.PrepareAsync(Manifest(), Platform, null, default)).PreparedId, false, null, default);

        AddRelease(_releases, _downloads, "v1", Day1, bytes, publisherDigest: false);

        var ex = await Assert.ThrowsAsync<InstallException>(() => installer.PrepareAsync(Manifest(), Platform, "v1", default));
        Assert.Equal(InstallFailure.ChecksumDropped, ex.Failure);
    }

    [Fact]
    public async Task A_new_version_without_a_checksum_after_verified_ones_comes_with_a_warning()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var installer = Installer();
        await installer.CommitAsync((await installer.PrepareAsync(Manifest(), Platform, null, default)).PreparedId, false, null, default);

        AddRelease(_releases, _downloads, "v2", Day2, FakeProviderZip("v2"), publisherDigest: false);
        var next = await installer.PrepareAsync(Manifest(), Platform, null, default);

        Assert.Equal("v2", next.Version);
        Assert.True(next.RequiresApproval);
        Assert.Contains("publisher checksum", Assert.Single(next.Warnings));
    }

    [Fact]
    public async Task A_download_that_is_not_a_valid_package_is_not_installed()
    {
        AddRelease(_releases, _downloads, "v1", Day1, BrokenBundleZip("v1"));
        var installer = Installer();
        var prepared = await installer.PrepareAsync(Manifest(), Platform, null, default);

        var ex = await Assert.ThrowsAsync<InstallException>(() => installer.CommitAsync(prepared.PreparedId, false, null, default));

        Assert.Equal(InstallFailure.ValidationFailed, ex.Failure);
        Assert.Contains("app/index.html", ex.Message); // says which file did not match
        Assert.Empty(_records.All);
        Assert.False(Directory.Exists(Path.Combine(_options.InstallRoot, "fakeprov")));
        Assert.True(StagingIsEmpty());
    }

    [Fact]
    public async Task A_download_with_no_package_description_is_not_installed()
    {
        AddRelease(_releases, _downloads, "v1", Day1, ZipWithEntry("readme.txt", "just a file"));
        var installer = Installer();
        var prepared = await installer.PrepareAsync(Manifest(), Platform, null, default);

        var ex = await Assert.ThrowsAsync<InstallException>(() => installer.CommitAsync(prepared.PreparedId, false, null, default));

        Assert.Equal(InstallFailure.ValidationFailed, ex.Failure);
        Assert.Empty(_records.All);
    }

    [Fact]
    public async Task An_archive_entry_that_escapes_its_folder_is_rejected_and_nothing_is_written_outside()
    {
        var evilTarget = Path.Combine(_root, "evil.txt");
        AddRelease(_releases, _downloads, "v1", Day1, ZipWithEntry("../../evil.txt", "owned"));
        var installer = Installer();
        var prepared = await installer.PrepareAsync(Manifest(), Platform, null, default);

        var ex = await Assert.ThrowsAsync<InstallException>(() => installer.CommitAsync(prepared.PreparedId, false, null, default));

        Assert.Equal(InstallFailure.ArchiveRejected, ex.Failure);
        Assert.False(File.Exists(evilTarget));
        Assert.False(File.Exists(Path.Combine(_root, "staging", "evil.txt")));
        Assert.Empty(_records.All);
    }

    [Fact]
    public async Task Cancel_discards_the_waiting_download()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"), publisherDigest: false);
        var installer = Installer();
        var prepared = await installer.PrepareAsync(Manifest(), Platform, null, default);

        installer.Cancel(prepared.PreparedId);

        Assert.True(StagingIsEmpty());
        var ex = await Assert.ThrowsAsync<InstallException>(() => installer.CommitAsync(prepared.PreparedId, true, null, default));
        Assert.Equal(InstallFailure.NotFound, ex.Failure);
    }

    [Fact]
    public async Task A_release_without_a_matching_file_names_the_files_it_does_have()
    {
        var url = new Uri("https://github.com/test/repo/releases/download/v9/other-v9-linux-arm.tar.gz");
        _releases.Releases.Add(new ReleaseInfo("v9", Day2, false, [new ReleaseAsset("other-v9-linux-arm.tar.gz", url, 10, null)]));

        var ex = await Assert.ThrowsAsync<InstallException>(() => Installer().PrepareAsync(Manifest(), Platform, null, default));

        Assert.Equal(InstallFailure.NotFound, ex.Failure);
        Assert.Contains("No release has a download for this platform.", ex.Message);
        Assert.Contains("The newest release (v9) has: other-v9-linux-arm.tar.gz.", ex.Message);   // so a wrong file-name pattern can be fixed from the message alone
    }

    [Fact]
    public async Task Installing_the_same_version_twice_is_refused()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var installer = Installer();
        await installer.CommitAsync((await installer.PrepareAsync(Manifest(), Platform, null, default)).PreparedId, false, null, default);

        var again = await installer.PrepareAsync(Manifest(), Platform, "v1", default);
        var ex = await Assert.ThrowsAsync<InstallException>(() => installer.CommitAsync(again.PreparedId, false, null, default));

        Assert.Equal(InstallFailure.AlreadyInstalled, ex.Failure);
    }

    [Fact]
    public async Task Rolling_back_switches_the_current_version_without_downloading()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var installer = Installer();
        await installer.CommitAsync((await installer.PrepareAsync(Manifest(), Platform, null, default)).PreparedId, false, null, default);
        AddRelease(_releases, _downloads, "v2", Day2, FakeProviderZip("v2"));
        await installer.CommitAsync((await installer.PrepareAsync(Manifest(), Platform, null, default)).PreparedId, false, null, default);
        Assert.Equal("v2", _records.All.Single(r => r.IsCurrent).Version);

        await installer.SetCurrentAsync("fakeprov", "v1", default);

        Assert.Equal("v1", _records.All.Single(r => r.IsCurrent).Version);
        var missing = await Assert.ThrowsAsync<InstallException>(() => installer.SetCurrentAsync("fakeprov", "v9", default));
        Assert.Equal(InstallFailure.NotFound, missing.Failure);
    }
}
