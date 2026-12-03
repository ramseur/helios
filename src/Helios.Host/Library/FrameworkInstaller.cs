// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using Helios.Domain;
using Helios.Host.Audit;
using Helios.Providers;
using Helios.Providers.Runtime.Install;
using static Helios.Providers.Runtime.Install.FolderCleanup;

namespace Helios.Host.Library;

public enum FrameworkPhase { Downloading, Verified, Installing, Verifying, Done, Failed, Cancelled }

/// <summary>A snapshot of the one framework install running (or the last one that ran). Replaced, never changed, so a page can read it safely.</summary>
public sealed record FrameworkJob(
    string ProviderId, string Name, string Version, FrameworkPhase Phase, string Message, long BytesDone, long BytesTotal,
    IReadOnlyList<(string Name, long Size, string Sha256)> Files, string? LogPath, DateTimeOffset StartedAt)
{
    public bool IsRunning => Phase is FrameworkPhase.Downloading or FrameworkPhase.Installing or FrameworkPhase.Verifying;
}

/// <summary>
/// Installs an emsdk-based framework (Emscripten) in two steps an admin can see. First Helios downloads the installer and every archive itself and
/// checks each against the SHA-256 shipped with Helios (the installer checks nothing of its own); a mismatch discards everything. After the admin
/// approves, Helios unpacks the installer, places the checked archives where it looks for them, runs its install and activate commands (fixed
/// arguments, scrubbed environment, time limit, output logged), compiles a tiny program as proof, and records the install. One install at a time.
/// This is not a sandbox: the installer's own programs run as the Helios account.
/// </summary>
public sealed class FrameworkInstaller(
    InstallerOptions options, IFrameworkDownloader downloader, IProcessRunner processes, IServiceScopeFactory scopes, AuditLog audit, TimeProvider clock, ILogger<FrameworkInstaller>? logger = null)
{
    public static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(20);
    public const int MaxPathLength = 100;

    private readonly object _gate = new();
    private FrameworkJob? _job;
    private CancellationTokenSource? _cancel;
    private string? _stagingDir;
    private ProviderManifest? _manifest;

    /// <summary>The install in progress, or the last one (so its result stays visible until another starts).</summary>
    public FrameworkJob? Current { get { lock (_gate) return _job; } }

    public static string FolderFor(InstallerOptions options, string providerId, string version) =>
        Path.GetFullPath(Path.Combine(options.Frameworks, providerId, version));

    /// <summary>Why this framework can't be installed on this host, or null if it can.</summary>
    public static string? WhyNot(ProviderManifest manifest, string platform, SpaceCheck space)
    {
        if (manifest.Role != ProviderRoles.Framework || manifest.Framework is not { Install: { } install })
            return $"{manifest.DisplayName} has no install description yet.";
        if (!install.Archives.TryGetValue(platform, out var files) || files.Count == 0)
            return $"There are no checked downloads for {platform} yet, so {manifest.DisplayName} can't be installed on this host.";
        if (space.Enough == false)
            return $"Not enough room on the disk: {FrameworkSpace.Size(space.FreeBytes!.Value)} free, {FrameworkSpace.Size(space.NeededBytes)} needed.";
        if (space.InstallPath.Length > MaxPathLength)
            return $"The install folder's path is {space.InstallPath.Length} characters long, and the installer fails under long paths on Windows. Set Helios:FrameworksPath to a short folder such as C:\\hx.";
        return null;
    }

    // ------------------------------------------------------------------ step 1: download and check

    /// <summary>Starts downloading and checking. Returns at once; the work continues in the background and shows in <see cref="Current"/>.</summary>
    public async Task StartAsync(ProviderManifest manifest, string platform, string? actor, CancellationToken ct)
    {
        var info = manifest.Framework;
        var space = info is null ? new SpaceCheck("", 0, null, false) : FrameworkSpace.Check(info, manifest.Id, options.Frameworks, platform);
        if (WhyNot(manifest, platform, space) is { } reason) throw new InstallException(InstallFailure.UnsupportedSource, reason);

        using (var scope = scopes.CreateScope())
        {
            var records = scope.ServiceProvider.GetRequiredService<IInstallRecordStore>();
            if ((await records.ListAsync(manifest.Id, ct)).Any(r => r.Version == info!.Version))
                throw new InstallException(InstallFailure.AlreadyInstalled, $"{manifest.DisplayName} {info!.Version} is already installed.");
        }

        var install = info!.Install!;
        var files = new List<FrameworkFile> { install.Emsdk };
        files.AddRange(install.Archives[platform]);

        CancellationTokenSource cancel;
        string staging;
        lock (_gate)
        {
            if (_job?.IsRunning == true || _job?.Phase == FrameworkPhase.Verified)
                throw new InstallException(InstallFailure.InUse, "Another framework install is in progress. Finish or cancel it first.");
            _cancel?.Dispose();
            cancel = _cancel = new CancellationTokenSource();
            staging = _stagingDir = Path.Combine(options.StagingRoot, "framework-" + Guid.NewGuid().ToString("N"));
            _manifest = manifest;
            _job = new FrameworkJob(manifest.Id, manifest.DisplayName, info.Version, FrameworkPhase.Downloading, "Starting the download.", 0,
                files.Sum(f => f.Size), [], null, clock.GetUtcNow());
        }

        _ = Task.Run(() => DownloadAsync(manifest, files, staging, actor, cancel.Token), CancellationToken.None);
    }

    private async Task DownloadAsync(ProviderManifest manifest, List<FrameworkFile> files, string staging, string? actor, CancellationToken ct)
    {
        var checkedFiles = new List<(string, long, string)>();
        long before = 0;
        try
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                Update(j => j with { Message = $"Downloading {file.Name} ({FrameworkSpace.Size(file.Size)})." });
                var path = Path.Combine(staging, SafeName(file.Name));
                var done = before;
                var result = await downloader.DownloadAsync(new Uri(file.Url), path, file.Size, new Progress<long>(n => Update(j => j with { BytesDone = done + n })), ct);

                if (result.Size != file.Size)
                    throw new InstallException(InstallFailure.IntegrityMismatch, $"{file.Name} is not the size it is pinned to, so everything was discarded.");
                if (!string.Equals(result.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InstallException(InstallFailure.IntegrityMismatch, $"{file.Name} does not match the checksum shipped with Helios, so everything was discarded.");
                checkedFiles.Add((file.Name, result.Size, result.Sha256));
                before += file.Size;
            }

            Update(j => j with { Phase = FrameworkPhase.Verified, Message = "Every file matches the checksum shipped with Helios. Approve to install.", BytesDone = j.BytesTotal, Files = checkedFiles });
        }
        catch (OperationCanceledException)
        {
            DeleteQuietly(staging);
            Update(j => j with { Phase = FrameworkPhase.Cancelled, Message = "Cancelled. Everything downloaded was discarded." });
        }
        catch (Exception ex) when (ex is InstallException or HttpRequestException or IOException)
        {
            DeleteQuietly(staging);
            await FailAsync(manifest, actor, ex is HttpRequestException ? "Couldn't reach the download site." : ex.Message, "Framework download failed");
        }
        catch (Exception ex)
        {
            // Anything else must still end the job: this runs in the background, and an escaped error would leave the page saying "Downloading" and refuse every later install.
            logger?.LogError(ex, "The framework download stopped unexpectedly.");
            DeleteQuietly(staging);
            await FailAsync(manifest, actor, "The download stopped because of an unexpected problem. Helios's log has the details.", "Framework download failed");
        }
    }

    // ------------------------------------------------------------------ step 2: approve, install, verify

    /// <summary>Starts the install of what was downloaded and checked. Only valid once the download is <see cref="FrameworkPhase.Verified"/>.</summary>
    public void Approve(string? actor, int? userId)
    {
        ProviderManifest manifest;
        string staging;
        CancellationToken ct;
        lock (_gate)
        {
            if (_job is not { Phase: FrameworkPhase.Verified } || _manifest is null || _stagingDir is null)
                throw new InstallException(InstallFailure.NotFound, "There is no checked download waiting. Start the install again.");
            manifest = _manifest;
            staging = _stagingDir;
            _cancel?.Dispose();
            ct = (_cancel = new CancellationTokenSource()).Token;
            _job = _job with { Phase = FrameworkPhase.Installing, Message = "Unpacking the installer." };
        }

        _ = Task.Run(() => InstallAsync(manifest, staging, actor, userId, ct), CancellationToken.None);
    }

    private async Task InstallAsync(ProviderManifest manifest, string staging, string? actor, int? userId, CancellationToken ct)
    {
        var info = manifest.Framework!;
        var install = info.Install!;
        var dir = FolderFor(options, manifest.Id, info.Version);
        // Kept outside the install folder so it survives a failed install (which deletes the folder): that is when it is needed.
        var log = Path.Combine(options.StagingRoot, $"{manifest.Id}-install.log");
        try
        {
            if (File.Exists(log)) File.Delete(log);
            // The staged files must still be the files that were checked.
            foreach (var file in new[] { install.Emsdk }.Concat(install.Archives[Helios.Providers.Runtime.ProviderManifestLoader.CurrentPlatform()]))
            {
                var path = Path.Combine(staging, SafeName(file.Name));
                await using var stream = File.OpenRead(path);
                var again = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
                if (!string.Equals(again, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InstallException(InstallFailure.IntegrityMismatch, $"{file.Name} changed after it was checked, so the install was stopped.");
            }

            if (Directory.Exists(dir)) DeleteQuietly(dir); // a half install from an earlier failure
            var unpacked = Path.Combine(staging, "unpacked");
            ArchiveExtractor.Extract(Path.Combine(staging, SafeName(install.Emsdk.Name)), unpacked);
            var entries = Directory.GetFileSystemEntries(unpacked);
            var root = entries.Length == 1 && Directory.Exists(entries[0]) ? entries[0] : unpacked;
            Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
            Directory.Move(root, dir);

            var downloads = Directory.CreateDirectory(Path.Combine(dir, "downloads")).FullName;
            foreach (var file in install.Archives[Helios.Providers.Runtime.ProviderManifestLoader.CurrentPlatform()])
            {
                var placed = Path.Combine(downloads, SafeName(file.Name));
                File.Move(Path.Combine(staging, SafeName(file.Name)), placed);
                if (file.BootstrapInto is { Length: > 0 } into) Bootstrap(dir, placed, into, file.BootstrapTool);
            }

            Update(j => j with { Message = $"Installing {manifest.DisplayName} {info.Version}. This takes a few minutes.", LogPath = log });
            await RunEmsdkAsync(dir, log, ["install", install.SdkName], ct);
            await RunEmsdkAsync(dir, log, ["activate", install.SdkName], ct);

            Update(j => j with { Phase = FrameworkPhase.Verifying, Message = "Compiling a small program to check it works." });
            await VerifyAsync(dir, log, ct);

            DeleteQuietly(downloads); // the archives are not needed once it is installed
            using (var scope = scopes.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<IInstallRecordStore>().AddCurrentAsync(new InstalledProviderVersion
                {
                    ProviderId = manifest.Id,
                    Version = info.Version,
                    AssetName = install.Emsdk.Name,
                    Sha256 = install.Emsdk.Sha256,
                    Integrity = IntegrityLevel.PublisherChecksum,
                    InstalledAt = clock.GetUtcNow(),
                    InstallPath = dir,
                }, CancellationToken.None);
            }

            await audit.OkAsync(actor, AuditAreas.Providers, "Installed a framework", $"{manifest.DisplayName} {info.Version}; every download matched the checksum shipped with Helios");
            Update(j => j with { Phase = FrameworkPhase.Done, Message = $"{manifest.DisplayName} {info.Version} is installed and compiled a test program." });
        }
        catch (OperationCanceledException)
        {
            DeleteQuietly(dir);
            Update(j => j with { Phase = FrameworkPhase.Cancelled, Message = "Cancelled. What was installed so far was removed." });
        }
        catch (Exception ex) when (ex is InstallException or IOException or UnauthorizedAccessException)
        {
            DeleteQuietly(dir);
            await FailAsync(manifest, actor, ex.Message, "Framework install failed");
        }
        catch (Exception ex)
        {
            // See DownloadAsync: an unexpected error must still end the job instead of leaving it "Installing" until a restart.
            logger?.LogError(ex, "The framework install stopped unexpectedly.");
            DeleteQuietly(dir);
            await FailAsync(manifest, actor, "The install stopped because of an unexpected problem. Helios's log has the details.", "Framework install failed");
        }
        finally
        {
            DeleteQuietly(staging);
        }
    }

    /// <summary>Unpacks an archive the installer needs in order to start (Python) into the folder it looks in, flattening one wrapping folder.</summary>
    private static void Bootstrap(string dir, string archive, string into, string? tool)
    {
        var target = Path.GetFullPath(Path.Combine(dir, into));
        if (!LibraryPaths.IsInside(Path.GetFullPath(dir), target))
            throw new InstallException(InstallFailure.SourceNotAllowed, "A file in the framework description would unpack outside its folder.");

        var temp = target + ".unpack";
        ArchiveExtractor.Extract(archive, temp);
        var entries = Directory.GetFileSystemEntries(temp);
        var root = entries.Length == 1 && Directory.Exists(entries[0]) ? entries[0] : temp;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(root, target);
        DeleteQuietly(temp);
        if (tool is { Length: > 0 }) File.WriteAllText(Path.Combine(target, ".emsdk_version"), tool + "\n");
    }

    private async Task RunEmsdkAsync(string dir, string log, string[] arguments, CancellationToken ct)
    {
        var exit = await processes.RunAsync(new ProcessSpec(
            "cmd.exe", ["/d", "/c", Path.Combine(dir, "emsdk.bat"), .. arguments], dir, Environment(dir), StepTimeout, log), ct);
        if (exit != 0) throw new InstallException(InstallFailure.ValidationFailed, $"The installer's '{arguments[0]}' step failed (exit code {exit}). Its output is in {log}.");
    }

    private async Task VerifyAsync(string dir, string log, CancellationToken ct)
    {
        var work = Directory.CreateDirectory(Path.Combine(dir, "verify")).FullName;
        await File.WriteAllTextAsync(Path.Combine(work, "t.c"), "#include <stdio.h>\nint main(void){printf(\"hi\\n\");return 0;}\n", ct);
        await File.WriteAllTextAsync(Path.Combine(work, "build.cmd"),
            $"@echo off\r\ncall \"{Path.Combine(dir, "emsdk_env.bat")}\" >nul 2>&1\r\nemcc t.c -O2 -o t.js\r\n", ct);

        var exit = await processes.RunAsync(new ProcessSpec("cmd.exe", ["/d", "/c", Path.Combine(work, "build.cmd")], work, Environment(dir), StepTimeout, log), ct);
        var wasm = Path.Combine(work, "t.wasm");
        if (exit != 0 || !File.Exists(wasm))
            throw new InstallException(InstallFailure.ValidationFailed, $"It installed but could not compile a test program (exit code {exit}). Its output is in {log}.");

        var head = new byte[4];
        await using (var stream = File.OpenRead(wasm)) await stream.ReadExactlyAsync(head, ct);
        if (!head.SequenceEqual(new byte[] { 0x00, 0x61, 0x73, 0x6D }))
            throw new InstallException(InstallFailure.ValidationFailed, "The test program it built is not WebAssembly.");
        DeleteQuietly(work);
    }

    private static readonly string[] MachineSettings =
    [
        "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432",
        "ProgramData", "ALLUSERSPROFILE", "PUBLIC", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "OS",
    ];

    /// <summary>Nothing from Helios's own environment (so no secrets): only what Windows programs need, with temp and home folders inside the install.</summary>
    internal static Dictionary<string, string> Environment(string dir)
    {
        var system = System.Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        var temp = Directory.CreateDirectory(Path.Combine(dir, "tmp")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(dir, "home")).FullName;
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = system, ["windir"] = system, ["ComSpec"] = Path.Combine(system, "System32", "cmd.exe"),
            ["PATH"] = Path.Combine(system, "System32"), ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
            ["TEMP"] = temp, ["TMP"] = temp, ["USERPROFILE"] = home, ["HOME"] = home, ["APPDATA"] = home, ["LOCALAPPDATA"] = home,
            ["EMSDK_KEEP_DOWNLOADS"] = "1",
        };
        // Machine-level settings the installer's Python reads (emsdk.py fails without ProgramFiles). None of these is user-specific or secret.
        foreach (var name in MachineSettings)
            if (System.Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) env[name] = value;
        return env;
    }

    // ------------------------------------------------------------------ cancel and remove

    /// <summary>Stops a download or install, or throws away a checked download that was never approved.</summary>
    public void Cancel()
    {
        string? staging;
        lock (_gate)
        {
            if (_job is not { } job || job.Phase is FrameworkPhase.Done or FrameworkPhase.Failed or FrameworkPhase.Cancelled) return;
            staging = _stagingDir;
            if (job.Phase == FrameworkPhase.Verified)
            {
                _job = job with { Phase = FrameworkPhase.Cancelled, Message = "Cancelled. Everything downloaded was discarded." };
                if (staging is not null) DeleteQuietly(staging);
                return;
            }
            _cancel?.Cancel();
        }
    }

    public async Task RemoveAsync(string providerId, string version, string? actor, CancellationToken ct)
    {
        lock (_gate)
            if (_job?.IsRunning == true) throw new InstallException(InstallFailure.InUse, "An install is running. Wait for it or cancel it first.");

        using var scope = scopes.CreateScope();
        var records = scope.ServiceProvider.GetRequiredService<IInstallRecordStore>();
        var record = (await records.ListAsync(providerId, ct)).FirstOrDefault(r => r.Version == version)
            ?? throw new InstallException(InstallFailure.NotFound, "That version isn't installed.");

        var dir = Path.GetFullPath(record.InstallPath);
        var root = Path.GetFullPath(options.Frameworks) + Path.DirectorySeparatorChar;
        if (!dir.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InstallException(InstallFailure.SourceNotAllowed, "That install is outside the frameworks folder, so Helios won't delete it.");

        DeleteQuietly(dir);
        if (Directory.Exists(dir)) throw new InstallException(InstallFailure.InUse, "Some of its files are in use and couldn't be deleted. Try again in a moment.");
        await records.RemoveAsync(providerId, version, ct);
        await audit.OkAsync(actor, AuditAreas.Providers, "Removed a framework", $"{providerId} {version}; apps already built are plain files and were not touched");
        lock (_gate) if (_job?.ProviderId == providerId) _job = null;
    }

    // ------------------------------------------------------------------ helpers

    private async Task FailAsync(ProviderManifest manifest, string? actor, string message, string action)
    {
        // The audit entry first, then the final state, as on success: anything that sees "Failed" can rely on the entry being there. The job ends either way.
        try { await audit.WarnAsync(actor, AuditAreas.Providers, action, $"{manifest.DisplayName}: {message}"); }
        finally { Update(j => j with { Phase = FrameworkPhase.Failed, Message = message }); }
    }

    private void Update(Func<FrameworkJob, FrameworkJob> change)
    {
        lock (_gate) if (_job is not null) _job = change(_job);
    }

    private static string SafeName(string name)
    {
        var plain = Path.GetFileName(name);
        if (plain.Length == 0 || plain != name) throw new InstallException(InstallFailure.SourceNotAllowed, "A file in the framework description has an unsafe name.");
        return plain;
    }

    
}
