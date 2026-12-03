// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Domain;
using Helios.Host.Audit;

namespace Helios.Host.Library;

public enum PackPhase { Running, Done, Failed, Cancelled }

/// <param name="EditId">Set when the build is being changed from an app's Edit page: the review that follows is that app's.</param>
/// <param name="FilesDigest">For an Edit: the digest of the build's files before build.json was written again. When the digest afterwards is the same, only build.json's own values changed, and the admin who changed them is the one who approves the result.</param>
/// <param name="OutsideChosen">The outside access options (a comma separated list of ids) the admin turned on in the same Edit. They are not saved yet: they are handed back to the review so they are approved with the new build.</param>
/// <summary>What the person said about a folder in Set up a folder as an app. The page to open, the WebAssembly file and the notices come from what Helios found, and can be changed.</summary>
public sealed record PackForm(
    string Folder, string Name, string Version, string? Publisher, string? SourceUrl, string License, string? TermsUrl,
    string Entry, string? Wasm, string? Notices, string? Network, string? Arguments, int? EditId = null, string? OutsideChosen = null, string? FilesDigest = null);

/// <summary>A snapshot of the set-up running (or the last one that ran). Replaced, never changed, so a page can read it safely.</summary>
public sealed record PackJob(
    PackForm Form, PackPhase Phase, int Step, string Message, long BytesDone, long BytesTotal, int Files, long Bytes, int Restarts, DateTimeOffset StartedAt)
{
    public bool IsRunning => Phase == PackPhase.Running;
}

/// <summary>
/// Runs one "set up a folder as an app" at a time in the background: reads every file to give it a checksum, then writes <c>build.json</c> (to a temporary name, then renamed,
/// so stopping or failing leaves the folder as it was). If the files change while it runs, it starts the checksums again.
/// </summary>
public sealed class PackJobs(AuditLog audit, TimeProvider clock, ILogger<PackJobs>? logger = null)
{
    public const int MaxRestarts = 3;
    public const string NoticesFile = "app/NOTICES.txt";
    public const string StartOne = "start";

    private readonly object _gate = new();
    private PackJob? _job;
    private CancellationTokenSource? _cancel;

    public PackJob? Current { get { lock (_gate) return _job; } }

    /// <summary>Forgets a finished job once its result has been shown, so it is not shown again.</summary>
    public void Clear() { lock (_gate) if (_job is { IsRunning: false }) _job = null; }

    /// <summary>Why the answers can't be used, or null.</summary>
    public static string? Problem(PackForm form, FolderFinding found)
    {
        if (string.IsNullOrWhiteSpace(form.Name)) return "Enter a name for the app.";
        if (string.IsNullOrWhiteSpace(form.Version)) return "Enter a version. Anything that tells one copy from another will do; a date works.";
        if (string.IsNullOrWhiteSpace(form.License)) return "Enter the license, such as MIT. For software you own with no public license, use LicenseRef-Proprietary.";
        if (found.Problem is { } problem) return problem;
        if (!found.Pages.Contains(form.Entry, StringComparer.OrdinalIgnoreCase)) return "Choose one of the pages found in the app folder as the page to open.";
        if (found.Wasm.Count > 0 && form.Wasm is { Length: > 0 } wasm && !found.Wasm.Any(w => string.Equals(w.Path, wasm, StringComparison.OrdinalIgnoreCase))) return "Choose one of the WebAssembly files found in the app folder.";
        if (form.Notices is { Length: > 0 } notes && notes != StartOne && !found.Notices.Contains(notes, StringComparer.OrdinalIgnoreCase)) return "Choose one of the notices files found in the folder.";
        return null;
    }

    public string? Start(PackForm form, string? actor)
    {
        CancellationToken ct;
        lock (_gate)
        {
            if (_job?.IsRunning == true) return "A set-up is already running. Wait for it or stop it first.";
            _cancel?.Dispose();
            _cancel = new CancellationTokenSource();
            ct = _cancel.Token;
            _job = new PackJob(form, PackPhase.Running, 1, "Reading the folder.", 0, 0, 0, 0, 0, clock.GetUtcNow());
        }

        _ = Task.Run(() => RunAsync(form, actor, ct), CancellationToken.None);
        return null;
    }

    public void Cancel()
    {
        lock (_gate) if (_job?.IsRunning == true) _cancel?.Cancel();
    }

    private async Task RunAsync(PackForm form, string? actor, CancellationToken ct)
    {
        string? createdNotices = null;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var before = BundleSignature.OfFiles(form.Folder);
                var found = FolderScan.Scan(form.Folder);
                if (Problem(form, found) is { } problem) { Fail(problem); return; }
                Set(j => j with { Step = 2, Message = "Reading every file to give it a checksum.", Files = found.Files, Bytes = found.Bytes, BytesDone = 0, BytesTotal = found.Bytes });

                var notices = form.Notices;
                if (notices == StartOne)
                {
                    var path = Path.Combine(form.Folder, NoticesFile.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(path)) { File.WriteAllText(path, NoticesText(form)); createdNotices = path; }
                    notices = NoticesFile;
                }

                if (string.IsNullOrWhiteSpace(notices)) notices = null;

                var builds = BuildsFor(found, form.Wasm);
                var arguments = Split(form.Arguments, ' ');
                var request = new PackRequest(form.Name.Trim(), form.Version.Trim(), Blank(form.Publisher), form.License.Trim(), Blank(form.TermsUrl), Blank(form.SourceUrl),
                    form.Entry, builds, Split(form.Network, ',', ';', ' '), notices, Arguments: arguments.Count > 0 ? arguments : null);

                var report = await Task.Run(() => BundlePacker.Pack(form.Folder, request, (done, total) => Set(j => j with { BytesDone = done, BytesTotal = total }), ct), ct);
                if (!report.IsValid)
                {
                    if (createdNotices is not null) { TryDelete(createdNotices); createdNotices = null; }
                    Fail("The folder doesn't make a valid app yet: " + report.Describe(4));
                    return;
                }

                // Files that changed while they were being read: what was written no longer describes the folder, so it is done again.
                var after = BundleSignature.OfFiles(form.Folder);
                if (before is not null && after is not null && before != after && attempt < MaxRestarts)
                {
                    createdNotices = null;   // it is part of the folder now; the next round finds it there
                    Set(j => j with { Step = 1, Restarts = j.Restarts + 1, Message = "The files in the folder changed while they were being read, so the checksums are starting again." });
                    continue;
                }

                Set(j => j with { Phase = PackPhase.Done, Step = 3, Message = "build.json is written.", BytesDone = j.BytesTotal });
                await audit.OkAsync(actor, AuditAreas.Library, "Set up a folder as an app", $"{form.Name}: {form.Folder}, {report.FilesChecked} files; wrote build.json");
                return;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException || ex is AggregateException { InnerExceptions: [OperationCanceledException] })
        {
            if (createdNotices is not null) TryDelete(createdNotices);
            Set(j => j with { Phase = PackPhase.Cancelled, Message = "Stopped. The folder is exactly as it was." });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (createdNotices is not null) TryDelete(createdNotices);
            Fail(ex is UnauthorizedAccessException
                ? $"Helios is not allowed to write in {form.Folder}. Give the account Helios runs as permission to add files there, or choose another folder. Nothing was changed."
                : "A file could not be read: " + ex.Message + " Nothing was changed.");
            await audit.WarnAsync(actor, AuditAreas.Library, "Setting up a folder failed", $"{form.Folder}: {ex.Message}");
        }
        catch (Exception ex)
        {
            // This runs in the background: an unexpected error must still end the job, or the page would say it is running forever.
            logger?.LogError(ex, "Setting up a folder stopped unexpectedly.");
            if (createdNotices is not null) TryDelete(createdNotices);
            Fail("The set-up stopped because of an unexpected problem. Helios's log has the details. Nothing was changed.");
        }

        void Fail(string message) => Set(j => j with { Phase = PackPhase.Failed, Message = message });
    }

    /// <summary>The chosen WebAssembly file, and any other with a different width (a 32-bit and a 64-bit build are both used).</summary>
    public static IReadOnlyList<PackBuild> BuildsFor(FolderFinding found, string? chosen)
    {
        var first = found.Wasm.FirstOrDefault(w => string.Equals(w.Path, chosen, StringComparison.OrdinalIgnoreCase)) ?? found.Wasm.FirstOrDefault();
        if (first is null) return [];
        var builds = new List<PackBuild> { new(first.Target, first.Path) };
        builds.AddRange(found.Wasm.Where(w => w.Bits != first.Bits).GroupBy(w => w.Bits).Select(g => g.First()).Select(w => new PackBuild(w.Target, w.Path)));
        return builds;
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static List<string> Split(string? text, params char[] separators) =>
        (text ?? "").Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string NoticesText(PackForm f) =>
        $"{f.Name.Trim()} {f.Version.Trim()}{(Blank(f.Publisher) is { } p ? $", by {p}" : "")}\r\n\r\nLicense: {f.License.Trim()}\r\n" +
        (Blank(f.TermsUrl) is { } t ? $"License terms: {t}\r\n" : "") + (Blank(f.SourceUrl) is { } s ? $"Source: {s}\r\n" : "") +
        "\r\nThis file was started by Helios from the answers given when the folder was set up as an app. Edit it to name the app's components and carry their license texts.\r\n";

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Set(Func<PackJob, PackJob> change)
    {
        lock (_gate) if (_job is not null) _job = change(_job);
    }
}
