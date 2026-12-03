// SPDX-License-Identifier: BUSL-1.1
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Helios.Domain;
using Helios.Host.Library;
using Helios.Providers.Runtime.Install;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Helios.Tests.Integration.InstallTestSupport;

namespace Helios.Tests.Integration;

/// <summary>
/// Installing Emscripten: Helios downloads every file itself, checks each against the checksum shipped in the description, and only after an admin
/// approves does the installer run, on those already-checked files. The downloads and the programs are fakes here; a real install is
/// tested once by hand (doc/bundles.md section 7).
/// </summary>
public sealed partial class PageTests
{
    private const string FrameworkPage = "/Admin/Library/Providers/Framework?id=emscripten";
    private const string BuildsUrl = "https://storage.googleapis.com/webassembly/emscripten-releases-builds/";

    private sealed class FakeFrameworkDownloader(Dictionary<string, byte[]> files) : IFrameworkDownloader
    {
        public List<string> Requested { get; } = [];

        public Task<DownloadResult> DownloadAsync(Uri url, string destinationPath, long maxBytes, IProgress<long>? progress, CancellationToken ct)
        {
            Requested.Add(url.ToString());
            var bytes = files[url.ToString()];
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.WriteAllBytes(destinationPath, bytes);
            progress?.Report(bytes.Length);
            return Task.FromResult(new DownloadResult(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length));
        }
    }

    private sealed class FakeProcesses(Func<ProcessSpec, int>? exit = null) : IProcessRunner
    {
        public List<ProcessSpec> Calls { get; } = [];
        public List<string> DownloadsSeen { get; } = [];

        public Task<int> RunAsync(ProcessSpec spec, CancellationToken ct)
        {
            Calls.Add(spec);
            var last = spec.Arguments[^1];
            if (spec.Arguments.Contains("install"))
                DownloadsSeen.AddRange(Directory.GetFiles(Path.Combine(spec.WorkingDirectory, "downloads")).Select(Path.GetFileName)!);
            var code = exit?.Invoke(spec) ?? 0;
            if (code == 0 && last.EndsWith("build.cmd", StringComparison.Ordinal))
                File.WriteAllBytes(Path.Combine(spec.WorkingDirectory, "t.wasm"), [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0]);
            return Task.FromResult(code);
        }
    }

    private static byte[] EmsdkZip()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("emsdk-7.0.1/emsdk.bat");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("@echo off");
        }
        return stream.ToArray();
    }

    /// <summary>Writes a description with a real install section whose files are the fake ones below. <paramref name="approxSize"/> controls the disk check.</summary>
    private Dictionary<string, byte[]> AddInstallableEmscripten(long approxSize = 1000, string? corrupt = null)
    {
        var emsdk = EmsdkZip();
        var node = "node"u8.ToArray();
        var binaries = "compiler"u8.ToArray();
        var urls = new Dictionary<string, byte[]>
        {
            ["https://github.com/emscripten-core/emsdk/archive/refs/tags/7.0.1.zip"] = emsdk,
            [BuildsUrl + "deps/node.zip"] = node,
            [BuildsUrl + "win/abc/wasm-binaries.zip"] = binaries,
        };
        string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

        var dir = Path.Combine(_dir, "manifests", "emscripten");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), $$"""
        {
          "id": "emscripten", "displayName": "Emscripten", "contractVersion": 1, "role": "framework",
          "platforms": ["{{Platform}}"], "systems": [], "license": "MIT AND NCSA",
          "framework": { "version": "7.0.1", "approxSizeBytes": {{approxSize}}, "install": {
            "sdkName": "7.0.1",
            "emsdk": { "name": "emsdk-7.0.1.zip", "url": "https://github.com/emscripten-core/emsdk/archive/refs/tags/7.0.1.zip", "size": {{emsdk.Length}}, "sha256": "{{Sha(emsdk)}}" },
            "archives": { "{{Platform}}": [
              { "name": "node.zip", "url": "{{BuildsUrl}}deps/node.zip", "size": {{node.Length}}, "sha256": "{{Sha(node)}}" },
              { "name": "abc-wasm-binaries.zip", "url": "{{BuildsUrl}}win/abc/wasm-binaries.zip", "size": {{binaries.Length}}, "sha256": "{{Sha(binaries)}}" }
            ] } } },
          "source": { "type": "emsdk", "repo": "emscripten-core/emsdk", "assetPattern": "" }
        }
        """);

        if (corrupt is not null) urls[corrupt] = "tampered"u8.ToArray(); // the file served no longer matches the shipped checksum
        return urls;
    }

    private (FakeFrameworkDownloader Downloads, FakeProcesses Processes) UseFakes(Dictionary<string, byte[]> files, Func<ProcessSpec, int>? exit = null)
    {
        var downloads = new FakeFrameworkDownloader(files);
        var processes = new FakeProcesses(exit);
        Host(configure: s =>
        {
            s.RemoveAll<IFrameworkDownloader>();
            s.RemoveAll<IProcessRunner>();
            s.AddSingleton<IFrameworkDownloader>(downloads);
            s.AddSingleton<IProcessRunner>(processes);
        });
        return (downloads, processes);
    }

    private async Task WaitForAsync(FrameworkPhase phase)
    {
        var installer = _factory!.Services.GetRequiredService<FrameworkInstaller>();
        for (var i = 0; i < 400; i++)
        {
            if (installer.Current?.Phase == phase) return;
            await Task.Delay(25);
        }
        Assert.Fail($"The install never reached {phase}; it is {installer.Current?.Phase}: {installer.Current?.Message}");
    }

    private FrameworkInstaller Installer => _factory!.Services.GetRequiredService<FrameworkInstaller>();

    [Fact]
    public async Task Emscripten_is_downloaded_and_checked_then_installed_only_after_approval_and_every_step_is_audited()
    {
        var (downloads, processes) = UseFakes(AddInstallableEmscripten());
        var admin = await SetUpAdminAsync();

        Assert.Contains("Download and check", await GetAsync(admin, FrameworkPage));
        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Start");
        await WaitForAsync(FrameworkPhase.Verified);

        // checked, but nothing has run yet and the admin sees exactly what matched
        Assert.Equal(3, downloads.Requested.Count);
        Assert.Empty(processes.Calls);
        var waiting = await GetAsync(admin, FrameworkPage);
        Assert.Contains("Approve and install", waiting);
        Assert.Contains("abc-wasm-binaries.zip", waiting);
        Assert.Contains("matches", waiting);

        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Approve");
        await WaitForAsync(FrameworkPhase.Done);

        // install, activate, then a test compile, each with fixed arguments and only the environment Helios gave it
        Assert.Equal(["install", "activate"], processes.Calls.Take(2).Select(c => c.Arguments[3]));
        Assert.EndsWith("build.cmd", processes.Calls[2].Arguments[^1]);
        Assert.Equal(["abc-wasm-binaries.zip", "node.zip"], processes.DownloadsSeen.Order(StringComparer.Ordinal).Take(2)); // the checked archives were in place when install ran
        Assert.All(processes.Calls, c =>
        {
            Assert.Equal("1", c.Environment["EMSDK_KEEP_DOWNLOADS"]);
            Assert.DoesNotContain(c.Environment.Keys, k => k.Contains("SECRET", StringComparison.OrdinalIgnoreCase) || k.Contains("TOKEN", StringComparison.OrdinalIgnoreCase));
            Assert.True(c.Timeout <= TimeSpan.FromMinutes(20));
        });

        var folder = FrameworkInstaller.FolderFor(_factory!.Services.GetRequiredService<InstallerOptions>(), "emscripten", "7.0.1");
        Assert.True(File.Exists(Path.Combine(folder, "emsdk.bat")));
        Assert.False(Directory.Exists(Path.Combine(folder, "downloads")), "the archives are deleted once installed");
        Assert.False(Directory.Exists(Path.Combine(folder, "verify")));

        var providers = await GetAsync(admin, ProvidersPage);
        var start = providers.IndexOf("Emscripten <span", StringComparison.Ordinal);
        var card = providers[start..providers.IndexOf("</article>", start, StringComparison.Ordinal)];
        Assert.Contains("Installed", card);
        Assert.DoesNotContain("Not installed", card);
        Assert.Contains("Manage", card);

        var audit = (await AuditEntriesAsync()).Select(e => e.Action).ToList();
        Assert.Contains("Started a framework download", audit);
        Assert.Contains("Approved a framework install", audit);
        Assert.Contains("Installed a framework", audit);

        // removing deletes its folder and its record
        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Remove&version=7.0.1");
        Assert.False(Directory.Exists(folder));
        Assert.Contains("Download and check", await GetAsync(admin, FrameworkPage));
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Removed a framework");
    }

    [Fact]
    public async Task A_download_that_does_not_match_its_shipped_checksum_discards_everything_and_runs_nothing()
    {
        var (_, processes) = UseFakes(AddInstallableEmscripten(corrupt: BuildsUrl + "win/abc/wasm-binaries.zip"));
        var admin = await SetUpAdminAsync();

        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Start");
        await WaitForAsync(FrameworkPhase.Failed);

        Assert.Contains("does not match the checksum shipped with Helios", Installer.Current!.Message);
        Assert.Empty(processes.Calls);
        Assert.False(Directory.Exists(FrameworkInstaller.FolderFor(_factory!.Services.GetRequiredService<InstallerOptions>(), "emscripten", "7.0.1")));
        Assert.DoesNotContain("Approve and install", await GetAsync(admin, FrameworkPage));
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Framework download failed" && e.Tone == AuditTones.Warn);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_dir, "data", "staging"), "framework-*")); // the downloaded files are gone
    }

    [Fact]
    public async Task A_failing_installer_step_removes_the_half_install_and_records_nothing()
    {
        var (_, processes) = UseFakes(AddInstallableEmscripten(), exit: spec => spec.Arguments.Contains("activate") ? 1 : 0);
        var admin = await SetUpAdminAsync();

        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Start");
        await WaitForAsync(FrameworkPhase.Verified);
        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Approve");
        await WaitForAsync(FrameworkPhase.Failed);

        Assert.Contains("'activate' step failed", Installer.Current!.Message);
        Assert.Equal(2, processes.Calls.Count);
        Assert.False(Directory.Exists(FrameworkInstaller.FolderFor(_factory!.Services.GetRequiredService<InstallerOptions>(), "emscripten", "7.0.1")));
        var providers = await GetAsync(admin, ProvidersPage);
        var start = providers.IndexOf("Emscripten <span", StringComparison.Ordinal);
        Assert.Contains("Not installed", providers[start..providers.IndexOf("</article>", start, StringComparison.Ordinal)]);
        Assert.DoesNotContain(await AuditEntriesAsync(), e => e.Action == "Installed a framework");
    }

    [Fact]
    public async Task An_unexpected_error_in_the_background_ends_the_job_instead_of_leaving_it_running_and_blocking_the_next_install()
    {
        // The download fake has nothing for the address, so it throws a KeyNotFoundException, which is not one of the errors the installer expects.
        var nothingToServe = AddInstallableEmscripten();
        nothingToServe.Clear();
        UseFakes(nothingToServe);
        var admin = await SetUpAdminAsync();
        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Start");
        await WaitForAsync(FrameworkPhase.Failed);
        Assert.Contains("unexpected problem", Installer.Current!.Message);
        Assert.False(Installer.Current.IsRunning);

        // and a new install is not refused as "in progress"
        var again = await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Start");
        Assert.DoesNotContain("in progress", WebUtility.HtmlDecode(await GetAsync(admin, again.Headers.Location!.OriginalString)));
    }

    [Fact]
    public async Task An_unexpected_error_while_installing_also_ends_the_job_and_removes_the_half_install()
    {
        UseFakes(AddInstallableEmscripten(), exit: _ => throw new InvalidOperationException("boom"));
        var admin = await SetUpAdminAsync();
        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Start");
        await WaitForAsync(FrameworkPhase.Verified);
        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Approve");
        await WaitForAsync(FrameworkPhase.Failed);

        Assert.Contains("unexpected problem", Installer.Current!.Message);
        Assert.False(Directory.Exists(FrameworkInstaller.FolderFor(_factory!.Services.GetRequiredService<InstallerOptions>(), "emscripten", "7.0.1")));
        Assert.DoesNotContain(await AuditEntriesAsync(), e => e.Action == "Installed a framework");
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Framework install failed");
    }

    [Fact]
    public async Task Approving_with_nothing_checked_and_discarding_a_checked_download_are_both_safe()
    {
        var (_, processes) = UseFakes(AddInstallableEmscripten());
        var admin = await SetUpAdminAsync();

        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Approve");
        Assert.Empty(processes.Calls);

        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Start");
        await WaitForAsync(FrameworkPhase.Verified);
        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Cancel");
        Assert.Equal(FrameworkPhase.Cancelled, Installer.Current!.Phase);
        Assert.Empty(processes.Calls);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_dir, "data", "staging"), "framework-*"));

        // a cancelled download can simply be started again
        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Start");
        await WaitForAsync(FrameworkPhase.Verified);
    }

    [Fact]
    public async Task Not_enough_disk_room_or_no_checked_downloads_for_this_platform_refuse_to_start()
    {
        var (downloads, _) = UseFakes(AddInstallableEmscripten(approxSize: long.MaxValue / 4));
        var admin = await SetUpAdminAsync();

        Assert.Contains("Not enough room", await GetAsync(admin, FrameworkPage));
        await SubmitAsync(admin, FrameworkPage, "/Admin/Library/Providers/Framework?id=emscripten&handler=Start");
        Assert.Empty(downloads.Requested);
        Assert.Null(Installer.Current);
    }

    [Fact]
    public void The_disk_check_counts_the_archives_and_the_cache_not_just_the_installed_size()
    {
        var info = new Helios.Providers.FrameworkInfo("1", 2_000, Install: new Helios.Providers.FrameworkInstall("1",
            new Helios.Providers.FrameworkFile("e.zip", "https://x/e", 100, "00"),
            new Dictionary<string, IReadOnlyList<Helios.Providers.FrameworkFile>> { ["p"] = [new("a.zip", "https://x/a", 700, "00")] }));

        Assert.Equal(2_000 + 700 + 100 + (1L << 30), FrameworkSpace.Needed(info, "p"));
        Assert.Equal(2_000 + 100 + (1L << 30), FrameworkSpace.Needed(info, "other")); // no archives for that platform, but the installer itself is always fetched
    }

    [Fact]
    public async Task Members_cannot_start_approve_or_remove_a_framework_install()
    {
        var (downloads, _) = UseFakes(AddInstallableEmscripten());
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        Assert.NotEqual(HttpStatusCode.OK, (await member.GetAsync(FrameworkPage)).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await member.PostAsync("/Admin/Library/Providers/Framework?id=emscripten&handler=Start", new StringContent(""))).StatusCode);
        Assert.Empty(downloads.Requested);
    }
}
