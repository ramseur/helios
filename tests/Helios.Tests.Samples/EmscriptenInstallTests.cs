// SPDX-License-Identifier: BUSL-1.1
using System.Net.Http;
using Helios.Domain;
using Helios.Host.Audit;
using Helios.Host.Library;
using Helios.Providers.Runtime;
using Helios.Providers.Runtime.Install;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Helios.Tests.Samples;

/// <summary>
/// The real Emscripten install, end to end: the shipped description, the real downloads from GitHub and Google's build servers (about 0.8 GB, then about
/// 2 GB installed), every file checked against the shipped checksums, the real installer, and a real compile to WebAssembly. Like the other tests
/// here it never skips: without a folder it FAILS with the command to run. The folder must be SHORT (the installer fails under long Windows paths):
///   $env:HELIOS_FRAMEWORK_TEST_FOLDER = 'C:\hx'; dotnet test tests/Helios.Tests.Samples --filter Emscripten
/// The folder is deleted at the end, unless HELIOS_FRAMEWORK_KEEP is set (to build something else with the install by hand; delete the folder yourself). Windows only until other platforms have checked downloads.
/// </summary>
public sealed class EmscriptenInstallTests
{
    private sealed class MemoryRecords : IInstallRecordStore
    {
        public List<InstalledProviderVersion> Items { get; } = [];
        public Task<InstalledProviderVersion?> FindAsync(string providerId, string version, string assetName, CancellationToken ct) =>
            Task.FromResult(Items.FirstOrDefault(r => r.ProviderId == providerId && r.Version == version && r.AssetName == assetName));
        public Task<IReadOnlyList<InstalledProviderVersion>> ListAsync(string providerId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<InstalledProviderVersion>>(Items.Where(r => r.ProviderId == providerId).ToList());
        public Task<IReadOnlyList<InstalledProviderVersion>> ListAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<InstalledProviderVersion>>(Items.ToList());
        public Task AddCurrentAsync(InstalledProviderVersion record, CancellationToken ct) { Items.Add(record); return Task.CompletedTask; }
        public Task<bool> SetCurrentAsync(string providerId, string version, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> SetPinnedAsync(string providerId, string version, bool pinned, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> RemoveAsync(string providerId, string version, CancellationToken ct) => Task.FromResult(Items.RemoveAll(r => r.ProviderId == providerId && r.Version == version) > 0);
    }

    private static string ShippedManifest()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Helios.slnx"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? ".", "providers", "emscripten", "manifest.json");
    }

    [Fact]
    public async Task The_real_Emscripten_installs_with_every_download_checked_and_compiles_a_program()
    {
        var folder = Environment.GetEnvironmentVariable("HELIOS_FRAMEWORK_TEST_FOLDER");
        Assert.False(string.IsNullOrWhiteSpace(folder),
            "Set HELIOS_FRAMEWORK_TEST_FOLDER to a SHORT empty folder such as C:\\hx (about 3 GB is used and then deleted), then run this test again.");
        Assert.True(OperatingSystem.IsWindows(), "Only Windows has checked downloads so far.");
        Assert.False(Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder!).Any(), $"{folder} is not empty; use an empty folder.");

        var manifest = ProviderManifestLoader.Parse(File.ReadAllText(ShippedManifest()));
        var records = new MemoryRecords();
        var services = new ServiceCollection().AddSingleton<IInstallRecordStore>(_ => records).BuildServiceProvider();
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(60) };
        var options = new InstallerOptions { InstallRoot = folder!, StagingRoot = Path.Combine(folder!, "staging") };
        var installer = new FrameworkInstaller(options, new FrameworkDownloader(http), new SystemProcessRunner(),
            services.GetRequiredService<IServiceScopeFactory>(), new AuditLog(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<AuditLog>.Instance), TimeProvider.System);

        try
        {
            await installer.StartAsync(manifest, ProviderManifestLoader.CurrentPlatform(), "test", CancellationToken.None);
            await WaitAsync(installer, FrameworkPhase.Verified, TimeSpan.FromMinutes(30));
            Assert.Equal(4, installer.Current!.Files.Count); // the installer plus the three archives, each matched its shipped checksum

            installer.Approve("test", null);
            await WaitAsync(installer, FrameworkPhase.Done, TimeSpan.FromMinutes(30));

            var install = FrameworkInstaller.FolderFor(options, "emscripten", manifest.Framework!.Version);
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(install, "upstream", "emscripten"), "emcc.*")); // the compiler's launcher
            Assert.False(Directory.Exists(Path.Combine(install, "downloads")));
            Assert.Single(records.Items);

            // Build from source with the real compiler: the Helios Check sample in this repository becomes a valid app bundle
            var service = new SourceBuildService(new BuildOptions(Path.Combine(folder!, "builds")), new SystemProcessRunner(), TimeProvider.System);
            var build = await service.BuildAsync(HeliosCheckFolder(), install, CancellationToken.None);
            Assert.True(build.Succeeded, build.Message + " Log: " + (build.LogPath is { } l && File.Exists(l) ? string.Join(" | ", File.ReadLines(l).TakeLast(8)) : "none"));
            Assert.True(Helios.Apps.BundleValidator.Validate(build.BundleFolder!).IsValid);
            Assert.Equal(new byte[] { 0x00, 0x61, 0x73, 0x6D }, File.ReadAllBytes(Path.Combine(build.BundleFolder!, "app", "index.wasm"))[..4]);
            Assert.True(File.Exists(Path.Combine(build.SourceFolder!, "src", "main.c")));
            var page = File.ReadAllText(Path.Combine(build.BundleFolder!, "app", "index.html"));
            Assert.Contains("Helios Check", page);   // our shell page was used, not Emscripten's default
            Assert.Contains("index.js", page);       // and Emscripten put its loader script where the shell asked

            // Optionally refresh the copy that ships with Helios (samples/helios-check/dist); see that folder's README
            if (Environment.GetEnvironmentVariable("HELIOS_CHECK_DIST") is { Length: > 0 } dist)
            {
                if (Directory.Exists(dist)) Directory.Delete(dist, recursive: true);
                CopyFolder(build.BundleFolder!, dist);
            }
        }
        finally
        {
            var log = Path.Combine(folder!, "staging", "emscripten-install.log");
            if (File.Exists(log)) File.Copy(log, Path.Combine(Path.GetTempPath(), "helios-emscripten-install.log"), overwrite: true); // kept for diagnosis
            for (var i = 0; i < 5 && Directory.Exists(folder) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HELIOS_FRAMEWORK_KEEP")); i++)
            {
                try { Directory.Delete(folder!, recursive: true); } catch (IOException) { await Task.Delay(500); }
            }
        }
    }

    private static string HeliosCheckFolder()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Helios.slnx"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? ".", "samples", "helios-check");
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var sub in Directory.GetDirectories(from)) CopyFolder(sub, Path.Combine(to, Path.GetFileName(sub)));
    }

    private static async Task WaitAsync(FrameworkInstaller installer, FrameworkPhase phase, TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < until)
        {
            var job = installer.Current;
            if (job?.Phase == phase) return;
            if (job?.Phase is FrameworkPhase.Failed or FrameworkPhase.Cancelled) Assert.Fail($"The install {job.Phase}: {job.Message} (log: {job.LogPath})");
            await Task.Delay(500);
        }
        Assert.Fail($"Timed out waiting for {phase}; it is {installer.Current?.Phase}: {installer.Current?.Message}");
    }
}
