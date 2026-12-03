// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Domain;
using Helios.Host.Auth;
using Helios.Host.Library;
using Helios.Providers.Runtime.Install;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library;

/// <summary>Admin-only: build an app from source you own or are licensed to build, using the installed framework (Emscripten). The result is added like any other app.</summary>
public sealed class BuildModel(
    SourceBuildJobs jobs, PackJobs packs, LibraryService library, BuildCache builds, IInstallRecordStore installs, ProviderSettingsService settings, Helios.Host.Audit.AuditLog audit) : PageModel
{
    public const string FrameworkId = "emscripten";

    /// <summary>The project folder chosen in the folder picker, coming back to this page.</summary>
    [FromQuery(Name = "project")] public string? ProjectChosen { get; set; }
    [BindProperty] public string? ProjectFolder { get; set; }

    /// <summary>The folder chosen for Set up a folder as an app (comes back from the folder picker).</summary>
    [FromQuery(Name = "setup")] public string? SetupFolder { get; set; }

    /// <summary>Where the folder picker opens: beside the folder already chosen, or the host's drives.</summary>
    public string? SetupStart => ParentOf(SetupFolder);
    public string? ProjectStart => ParentOf(ProjectFolder);
    private static string? ParentOf(string? folder) => string.IsNullOrWhiteSpace(folder) ? null : System.IO.Path.GetDirectoryName(folder.Trim().TrimEnd(System.IO.Path.DirectorySeparatorChar, '/'));

    public BuildJob? Job { get; private set; }

    /// <summary>The set-up of a folder that is running, stopped or failed. A finished one has already sent the admin on to the review.</summary>
    public PackJob? Pack { get; private set; }

    public string Elapsed(DateTimeOffset started, DateTimeOffset? ended = null)
    {
        var span = (ended ?? TimeProvider.System.GetUtcNow()) - started;
        return $"{(int)span.TotalMinutes}:{span.Seconds:00}";
    }
    public string? NotReady { get; private set; }

    /// <summary>The state of one of the build's three steps, as a chip: done, running, waiting, or where it failed or was stopped.</summary>
    public string StepChip(BuildJob job, int step)
    {
        var done = job.Phase == BuildPhase.Done || step < job.Step;
        var (text, dot) = done ? ("Done", null)
            : step > job.Step ? ("Waiting", null)
            : job.Phase switch { BuildPhase.Running => ("Running", "warn"), BuildPhase.Failed => ("Failed", "bad"), _ => ("Stopped", "warn") };
        return dot is null ? $"<span class=\"chip\">{text}</span>" : $"<span class=\"chip\"><span class=\"dot {dot}\"></span>{text}</span>";
    }

    /// <summary>The compiler's latest lines: read from its log while it runs, and the saved end of it once the build has stopped.</summary>
    public IReadOnlyList<string> LatestOutput(BuildJob job) =>
        job.IsRunning ? (job.LogPath is { } log ? SourceBuildJobs.Tail(log) : []) : job.LogTail;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        // The set-up finished: go on to the review with the folder and name filled in.
        if (packs.Current is { Phase: PackPhase.Done } done)
        {
            packs.Clear();
            if (await SaveEditedAsync(done, ct) is { } saved) return saved;
            return done.Form.EditId is int edited ? RedirectToPage("/Admin/Library/Add", new { id = edited, outside = done.Form.OutsideChosen ?? "", rewrote = true }) : RedirectToPage("/Admin/Library/Add", new { folder = done.Form.Folder, name = done.Form.Name });
        }
        Pack = packs.Current;
        await LoadAsync(ct);
        ProjectFolder ??= ProjectChosen ?? Job?.Project;
        return Page();
    }

    /// <summary>
    /// An Edit changed only build.json's own values (every file is exactly the one that was approved) and the person who changed them is the admin who pressed Save: one Save is the approval,
    /// so the app is saved with the new build and the outside access chosen, with no second page. If any file differs, or the app was never approved by an admin, it returns null and the review decides.
    /// </summary>
    private async Task<IActionResult?> SaveEditedAsync(PackJob done, CancellationToken ct)
    {
        if (done.Form.EditId is not int id || done.Form.FilesDigest is null) return null;
        var row = await library.FindItemAsync(id, ct);
        if (row is null || row.Item.OperatorStatedAt is null) return null;
        if (builds.Manifest(done.Form.Folder)?.Manifest is not { } manifest || BundleManifest.FilesDigest(manifest.Files) != done.Form.FilesDigest) return null;

        var chosen = (done.Form.OutsideChosen ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToDictionary(o => o, _ => OutsideChoices.On);
        var result = await library.SaveAppAsync(id, new AppForm(row.Item.Name, row.Item.Category, row.Item.AppFolder, UseAppFolder: true, Provider: null, OperatorStated: true, ApproveBuild: false,
            Fingerprint: null, row.Item.DataFolder, chosen, ApproveRewrittenBuild: true), User.UserId(), ct);
        if (result.Id is null) return null;

        await audit.OkAsync(User.Identity!.Name, AuditAreas.Library, "Changed an app", result.AuditDetails + "; build.json was written again from the Edit page (every file unchanged)");
        TempData["Message"] = $"{row.Item.Name} was saved. build.json was written again with your changes, and the app is approved with the new build and the outside access you chose.";
        return RedirectToPage("/Admin/Library/Index");
    }

    public async Task<IActionResult> OnPostStartAsync(CancellationToken ct)
    {
        var dir = await FrameworkDirAsync(ct);
        if (dir.Problem is { } problem) { TempData["Error"] = problem; return RedirectToPage(); }
        if (string.IsNullOrWhiteSpace(ProjectFolder)) { TempData["Error"] = "Type the project's folder."; return RedirectToPage(); }

        try
        {
            jobs.Start(ProjectFolder.Trim(), dir.Path!, User.Identity!.Name);
            await audit.OkAsync(User.Identity!.Name, AuditAreas.Library, "Started a build from source", ProjectFolder.Trim());
        }
        catch (InstallException ex) { TempData["Error"] = ex.Message; }
        return RedirectToPage();
    }

    public IActionResult OnPostStopPack()
    {
        packs.Cancel();
        return RedirectToPage();
    }

    public IActionResult OnPostRetryPack()
    {
        if (packs.Current is { IsRunning: false } job && packs.Start(job.Form, User.Identity!.Name) is { } busy) TempData["Error"] = busy;
        return RedirectToPage();
    }

    public IActionResult OnPostDismissPack()
    {
        packs.Clear();
        return RedirectToPage();
    }

    public IActionResult OnPostCancel()
    {
        jobs.Cancel();
        return RedirectToPage();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Job = jobs.Current;
        NotReady = (await FrameworkDirAsync(ct)).Problem;
    }

    private async Task<(string? Path, string? Problem)> FrameworkDirAsync(CancellationToken ct)
    {
        var current = (await installs.ListAsync(FrameworkId, ct)).FirstOrDefault(r => r.IsCurrent);
        if (current is null) return (null, "Emscripten isn't installed. Install it under Providers first.");
        if (!await settings.IsOfferedAsync(FrameworkId, ct)) return (null, "Builds are turned off for Emscripten. Allow them on its Configure page.");
        return (current.InstallPath, null);
    }
}
