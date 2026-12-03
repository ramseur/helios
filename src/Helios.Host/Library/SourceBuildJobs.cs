// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Audit;
using Helios.Providers.Runtime.Install;

namespace Helios.Host.Library;

public enum BuildPhase { Running, Done, Failed, Cancelled }

/// <summary>A snapshot of the build running (or the last one that ran). Replaced, never changed, so a page can read it safely.</summary>
public sealed record BuildJob(string Project, BuildPhase Phase, string Message, BuildResult? Result, IReadOnlyList<string> LogTail, DateTimeOffset StartedAt, int Step = 1, string? LogPath = null, DateTimeOffset? EndedAt = null)
{
    public bool IsRunning => Phase == BuildPhase.Running;
}

/// <summary>Runs one build at a time in the background so an admin can watch it from a page. The work itself is <see cref="SourceBuildService"/>.</summary>
public sealed class SourceBuildJobs(SourceBuildService builds, AuditLog audit, TimeProvider clock, ILogger<SourceBuildJobs>? logger = null)
{
    private readonly object _gate = new();
    private BuildJob? _job;
    private CancellationTokenSource? _cancel;

    public BuildJob? Current { get { lock (_gate) return _job; } }

    public void Start(string projectFolder, string frameworkDir, string? actor)
    {
        CancellationToken ct;
        lock (_gate)
        {
            if (_job?.IsRunning == true) throw new InstallException(InstallFailure.InUse, "A build is already running. Wait for it or cancel it first.");
            _cancel?.Dispose();
            ct = (_cancel = new CancellationTokenSource()).Token;
            _job = new BuildJob(projectFolder, BuildPhase.Running, "Building. A first build can take a few minutes.", null, [], clock.GetUtcNow());
        }

        _ = Task.Run(() => RunAsync(projectFolder, frameworkDir, actor, ct), CancellationToken.None);
    }

    public void Cancel()
    {
        lock (_gate) if (_job?.IsRunning == true) _cancel?.Cancel();
    }

    private async Task RunAsync(string project, string frameworkDir, string? actor, CancellationToken ct)
    {
        try
        {
            var result = await builds.BuildAsync(project, frameworkDir, ct, step => Set(j => j with { Step = step }), log => Set(j => j with { LogPath = log }));
            var tail = result.LogPath is { } log && File.Exists(log) ? Tail(log) : [];
            if (result.Succeeded)
            {
                Set(j => j with { Phase = BuildPhase.Done, Message = result.Message, Result = result, LogTail = tail });
                await audit.OkAsync(actor, AuditAreas.Library, "Built an app from source", $"{project}: {result.Message} Fingerprint {result.Fingerprint?[..8]}");
            }
            else
            {
                Set(j => j with { Phase = BuildPhase.Failed, Message = result.Message, Result = result, LogTail = tail });
                await audit.WarnAsync(actor, AuditAreas.Library, "A build failed", $"{project}: {result.Message}");
            }
        }
        catch (OperationCanceledException)
        {
            Set(j => j with { Phase = BuildPhase.Cancelled, Message = "Cancelled. What was built so far was discarded." });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InstallException)
        {
            Set(j => j with { Phase = BuildPhase.Failed, Message = ex.Message });
            await audit.WarnAsync(actor, AuditAreas.Library, "A build failed", $"{project}: {ex.Message}");
        }
        catch (Exception ex)
        {
            // An unexpected error must still end the build: this runs in the background, and the page would say "Building" and refuse every later build.
            logger?.LogError(ex, "A build stopped unexpectedly.");
            Set(j => j with { Phase = BuildPhase.Failed, Message = "The build stopped because of an unexpected problem. Helios's log has the details." });
            await audit.WarnAsync(actor, AuditAreas.Library, "A build failed", $"{project}: unexpected problem");
        }
    }

    /// <summary>The last lines of a compiler log, for a page to show while the build runs (the file is being written, so it is read shared).</summary>
    public static string[] Tail(string log, int lines = 12)
    {
        try
        {
            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var last = new Queue<string>();
            while (reader.ReadLine() is { } line) { last.Enqueue(line); if (last.Count > lines) last.Dequeue(); }
            return last.ToArray();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private void Set(Func<BuildJob, BuildJob> change)
    {
        lock (_gate)
        {
            if (_job is null) return;
            var next = change(_job);
            _job = !next.IsRunning && next.EndedAt is null ? next with { EndedAt = clock.GetUtcNow() } : next;   // the time it stopped, so "ran for" stops counting
        }
    }
}
