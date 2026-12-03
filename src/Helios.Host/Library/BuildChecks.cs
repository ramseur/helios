// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Domain;

namespace Helios.Host.Library;

public enum CheckPhase { Running, Done, Failed, Cancelled }

/// <summary>A snapshot of one check of an app folder. Replaced, never changed, so a page can read it safely.</summary>
public sealed record BuildCheck(string Id, string Folder, CheckPhase Phase, long BytesDone, long BytesTotal, GateResult? Result, string? Message)
{
    public bool IsRunning => Phase == CheckPhase.Running;
}

/// <summary>
/// Runs the full check of an app's build (every file read and hashed) in the background, so an admin adding a multi-gigabyte game sees how far it has got instead of a
/// page that seems stuck. A finished check is remembered with what the folder looked like then (<see cref="BundleSignature"/>), so approving the build right after
/// seeing it does not read everything a second time; if anything in the folder changed since, the remembered result is not used.
/// </summary>
public sealed class BuildChecks(BuildCache builds, TimeProvider clock, ILogger<BuildChecks>? logger = null)
{
    private const int MaxJobs = 16;
    private static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);

    private sealed class Job(string id, string folder, string? dataFolder, string? signature, CancellationTokenSource cancel, DateTimeOffset started)
    {
        public string Id { get; } = id;
        public string Folder { get; } = folder;
        public string? DataFolder { get; } = dataFolder;
        public string? Signature { get; } = signature;
        public CancellationTokenSource Cancel { get; } = cancel;
        public DateTimeOffset Started { get; } = started;
        public DateTimeOffset Finished { get; set; }
        private volatile BuildCheck _state = null!;
        public long Done, Total; // written by the reading threads; only ever grow
        public BuildCheck Snapshot
        {
            get { var s = _state; return s.IsRunning ? s with { BytesDone = Interlocked.Read(ref Done), BytesTotal = Interlocked.Read(ref Total) } : s; }
            set => _state = value;
        }
        public BuildCheck State => _state;
        public Task Task { get; set; } = Task.CompletedTask;
    }

    /// <summary>How long a request waits for a check before it shows progress instead: a small app finishes inside this and needs no progress page.</summary>
    public TimeSpan QuickWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Held before a check starts reading. Zero in use; the tests raise it to see a check that is still running.</summary>
    public TimeSpan StartDelay { get; set; } = TimeSpan.Zero;

    private readonly object _gate = new();
    private readonly List<Job> _jobs = [];

    /// <summary>
    /// The check for this folder: an unfinished one that is already running, a finished one that still describes the folder as it is now, or a new one.
    /// <paramref name="signature"/> is the folder's <see cref="BundleSignature"/> taken just before.
    /// </summary>
    public BuildCheck StartOrGet(string folder, string? signature, string? dataFolder = null)
    {
        Job job;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            _jobs.RemoveAll(j => !j.Snapshot.IsRunning && now - j.Finished > KeepFor);

            var same = _jobs.LastOrDefault(j => string.Equals(j.Folder, folder, LibraryPaths.Comparison) && string.Equals(j.DataFolder, dataFolder, LibraryPaths.Comparison));
            if (same is not null && (same.Snapshot.IsRunning || (same.Snapshot.Phase == CheckPhase.Done && signature is not null && same.Signature == signature)))
                return same.Snapshot;
            if (same is not null) _jobs.Remove(same);
            while (_jobs.Count >= MaxJobs && _jobs.FirstOrDefault(j => !j.Snapshot.IsRunning) is { } old) _jobs.Remove(old);

            var cancel = new CancellationTokenSource();
            job = new Job(Guid.NewGuid().ToString("N"), folder, dataFolder, signature, cancel, now);
            job.Snapshot = new BuildCheck(job.Id, folder, CheckPhase.Running, 0, 0, null, null);
            _jobs.Add(job);
        }

        job.Task = Task.Run(() => RunAsync(job), CancellationToken.None);
        return job.Snapshot;
    }

    /// <summary>Waits up to <paramref name="wait"/> for the check to finish (a small app does, at once) and returns where it stands.</summary>
    public async Task<BuildCheck> WaitAsync(BuildCheck check, TimeSpan wait, CancellationToken ct)
    {
        Job? job;
        lock (_gate) job = _jobs.FirstOrDefault(j => j.Id == check.Id);
        if (job is null) return check;
        await Task.WhenAny(job.Task, Task.Delay(wait, ct));
        return job.Snapshot;
    }

    public BuildCheck? Find(string id)
    {
        lock (_gate) return _jobs.FirstOrDefault(j => j.Id == id)?.Snapshot;
    }

    /// <summary>The finished, valid check of this folder if the folder still looks as it did then; the full check need not run again.</summary>
    public GateResult? Completed(string folder, string? signature, string? dataFolder = null)
    {
        if (signature is null) return null;
        lock (_gate)
            return _jobs.LastOrDefault(j => string.Equals(j.Folder, folder, LibraryPaths.Comparison) && string.Equals(j.DataFolder, dataFolder, LibraryPaths.Comparison) && j.Snapshot.Phase == CheckPhase.Done && j.Signature == signature)?.Snapshot.Result;
    }

    public void Cancel(string id)
    {
        lock (_gate) _jobs.FirstOrDefault(j => j.Id == id && j.Snapshot.IsRunning)?.Cancel.Cancel();
    }

    private void Set(Job job, Func<BuildCheck, BuildCheck> change)
    {
        lock (_gate) job.Snapshot = change(job.State);
    }

    private async Task RunAsync(Job job)
    {
        try
        {
            if (StartDelay > TimeSpan.Zero) await Task.Delay(StartDelay, job.Cancel.Token);
            var result = await Task.Run(() => BundleGate.Check(job.Folder, null, (done, total) => { Interlocked.Exchange(ref job.Total, total); long seen; while ((seen = Interlocked.Read(ref job.Done)) < done && Interlocked.CompareExchange(ref job.Done, done, seen) != seen) { } }, job.Cancel.Token));
            if (result.Outcome != GateOutcome.Invalid && result.Fingerprint is not null && job.Signature is not null) builds.MarkVerified(job.Folder, result.Fingerprint, job.Signature);

            // The data folder, when the app has one, is read after the build and counts toward the same progress bar.
            if (job.DataFolder is not null && result.Outcome != GateOutcome.Invalid)
            {
                var before = Interlocked.Read(ref job.Total);
                var scan = await Task.Run(() => DataFolder.Scan(job.DataFolder, (done, total) =>
                {
                    Interlocked.Exchange(ref job.Total, before + total);
                    var now = before + done; long seen;
                    while ((seen = Interlocked.Read(ref job.Done)) < now && Interlocked.CompareExchange(ref job.Done, now, seen) != seen) { }
                }, job.Cancel.Token));
                result = result with { Data = scan };
            }
            Set(job, c => c with { Phase = CheckPhase.Done, Result = result, BytesDone = Interlocked.Read(ref job.Total), BytesTotal = Interlocked.Read(ref job.Total) });
        }
        catch (Exception ex) when (ex is OperationCanceledException || ex is AggregateException { InnerExceptions: [OperationCanceledException] })
        {
            Set(job, c => c with { Phase = CheckPhase.Cancelled, Message = "The check was stopped." });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Set(job, c => c with { Phase = CheckPhase.Failed, Message = "A file could not be read: " + ex.Message });
        }
        catch (Exception ex)
        {
            // This runs in the background: an unexpected error must still end the check, or the page would show it running forever.
            logger?.LogError(ex, "A build check stopped unexpectedly.");
            Set(job, c => c with { Phase = CheckPhase.Failed, Message = "The check stopped because of an unexpected problem. Helios's log has the details." });
        }
        finally
        {
            job.Finished = clock.GetUtcNow();
            job.Cancel.Dispose();
        }
    }
}
