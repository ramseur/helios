// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Domain;
using Helios.Host.Auth;
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library;

/// <summary>
/// Admin-only: add an app, or edit one (<c>?id=</c>). The admin types the app's folder and chooses what runs it: its own build in the folder (shown, then
/// approved by its fingerprint) or a provider. Nothing is saved until every check passes and the admin states they may host it.
/// </summary>
public sealed class AddModel(LibraryService library, CategoryService categoryService, Helios.Host.Audit.AuditLog audit, BuildCache builds, BuildChecks checks, PackJobs packs) : PageModel
{
    [BindProperty(SupportsGet = true)] public int? Id { get; set; }
    [BindProperty] public string? Name { get; set; }
    [BindProperty] public string? Category { get; set; } = Helios.Domain.LibraryCategories.App;   // a new app is filed under App unless the admin picks another
    [BindProperty] public string? FolderPath { get; set; }
    [BindProperty] public string? DataFolder { get; set; }
    [BindProperty] public bool UseAppFolder { get; set; }
    [BindProperty] public string? Provider { get; set; }
    [BindProperty] public bool Operator { get; set; }
    [BindProperty] public bool ApproveBuild { get; set; }
    [BindProperty] public string? Fingerprint { get; set; }

    /// <summary>The build's own values, edited on the Edit page (About the build). They are written back to <c>build.json</c>, and the app is approved again.</summary>
    [BindProperty] public bool AboutShown { get; set; }
    [BindProperty] public string? Version { get; set; }
    [BindProperty] public string? Publisher { get; set; }
    [BindProperty] public string? License { get; set; }
    [BindProperty] public string? TermsUrl { get; set; }
    [BindProperty] public string? SourceUrl { get; set; }
    [BindProperty] public string? Entry { get; set; }
    [BindProperty] public string? Wasm { get; set; }
    [BindProperty] public string? Notices { get; set; }
    [BindProperty] public string? Network { get; set; }
    [BindProperty] public string? Arguments { get; set; }

    /// <summary>The admin's choice per kind of outside access, by option id ("off" or "on"). Saved with the approval and part of the fingerprint.</summary>
    [BindProperty] public Dictionary<string, string> Outside { get; set; } = [];

    public OutsideChoices OutsideNow => OutsideChoices.FromForm(Outside);

    /// <summary>The fingerprint the approval tick covers: the build's, joined with the outside access chosen on the form.</summary>
    public string? ApprovalShown => BuildToApprove?.ApprovalFingerprint is { } fp ? OutsideNow.ApprovalFor(fp) : null;

    /// <summary>Back from writing build.json again (Edit changed the build's values): the outside access chosen in that Edit, filled in on the review but not saved until it is approved.</summary>
    [FromQuery(Name = "outside")] public string? PrefillOutside { get; set; }
    [FromQuery(Name = "rewrote")] public bool Rewrote { get; set; }

    /// <summary>Set by Build from source: the finished bundle's folder and the project's name, so adding it is one step.</summary>
    [FromQuery(Name = "folder")] public string? PrefillFolder { get; set; }
    [FromQuery(Name = "name")] public string? PrefillName { get; set; }
    [FromQuery(Name = "category")] public string? PrefillCategory { get; set; }
    [FromQuery(Name = "data")] public string? PrefillData { get; set; }

    public LibraryItem? Editing { get; private set; }
    public IReadOnlyList<string> Categories { get; private set; } = [];
    public IReadOnlyList<RunsWithOption> Options { get; private set; } = [];
    public string? Error { get; private set; }

    /// <summary>Where the folder picker opens: the folder that holds the current app folder, so its neighbours are shown; the host's drives when none is chosen yet.</summary>
    /// <summary>Where the picker opens for the data folder: beside the data folder, or beside the app folder when there is none yet.</summary>
    public string? DataPickerStart => string.IsNullOrWhiteSpace(DataFolder) ? PickerStart : System.IO.Path.GetDirectoryName(DataFolder.Trim().TrimEnd(System.IO.Path.DirectorySeparatorChar, '/'));

    public string? PickerStart => string.IsNullOrWhiteSpace(FolderPath) ? null : System.IO.Path.GetDirectoryName(FolderPath.Trim().TrimEnd(System.IO.Path.DirectorySeparatorChar, '/'));

    public GateResult? BuildToApprove { get; private set; }

    /// <summary>What is in the app folder now: its <c>build.json</c> as written (null if there is none) and what Helios finds beside it (the pages, WebAssembly files and notices to choose from).</summary>
    public BundleManifest? Current { get; private set; }
    public FolderFinding? Found { get; private set; }

    /// <summary>The app folder exists but has no <c>build.json</c>, so it needs Set up a folder as an app first.</summary>
    public bool NeedsSetUp { get; private set; }

    /// <summary>The check of the app folder that is still running: the page shows how far it has got and carries on by itself when it finishes.</summary>
    public BuildCheck? Checking { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (Id is int id)
        {
            Editing = (await library.FindItemAsync(id, ct))?.Item;
            if (Editing is null) return NotFound();
            Name = Editing.Name;
            Category = Editing.Category;
            FolderPath = Editing.AppFolder;
            DataFolder = Editing.DataFolder;
            Operator = Editing.OperatorStatedAt is not null;   // the statement made when it was added stands; the box shows it ticked instead of looking as if nothing was approved
            UseAppFolder = Editing.RunsWith == RunsWith.AppFolder;
            foreach (var option in OutsideChoices.Parse(Editing.OutsideAccess).Options) Outside[option] = OutsideChoices.On;
            if (Request.Query.ContainsKey("outside"))   // back from rewriting build.json: what was chosen in that Edit, not what is stored
            {
                Outside.Clear();
                foreach (var option in (PrefillOutside ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) Outside[option] = OutsideChoices.On;
            }
            Provider = UseAppFolder ? null : Editing.RunsWith;

            // Back from the folder picker: what was typed there, and the folder just chosen.
            if (!string.IsNullOrWhiteSpace(PrefillName)) Name = PrefillName;
            if (!string.IsNullOrWhiteSpace(PrefillCategory)) Category = PrefillCategory;
            if (!string.IsNullOrWhiteSpace(PrefillFolder)) FolderPath = PrefillFolder;
            if (!string.IsNullOrWhiteSpace(PrefillData)) DataFolder = PrefillData;                       // chosen in the picker
            if (Request.Query.ContainsKey("cleardata")) DataFolder = null;                               // the Clear link

            // An app whose build is no longer the approved one: show what is there now, with the one tick that approves it, instead of making the admin save first to see it.
            if (UseAppFolder && Directory.Exists(Editing.AppFolder)
                && !string.Equals(builds.ManifestFingerprint(Editing.AppFolder), Editing.BuildFingerprint?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                var gate = BundleGate.Check(Editing.AppFolder, null);
                if (gate.Outcome != GateOutcome.Invalid) BuildToApprove = gate;
                else Error = "The app folder is not a valid build. " + gate.Report.Describe(4);
            }
        }

        else
        {
            if (!string.IsNullOrWhiteSpace(PrefillData) && !Request.Query.ContainsKey("cleardata")) DataFolder = PrefillData;
            // From Build from source ("Add it as an app") or back from the folder picker: the folder and what was typed so far.
            Name = PrefillName;
            if (!string.IsNullOrWhiteSpace(PrefillCategory)) Category = PrefillCategory;
            if (!string.IsNullOrWhiteSpace(PrefillFolder))
            {
                FolderPath = PrefillFolder;
                UseAppFolder = System.IO.File.Exists(System.IO.Path.Combine(PrefillFolder.Trim(), BundleValidator.ManifestFile));   // a folder with its own build runs with it
                if (UseAppFolder) await ReviewAsync(ct);   // coming from Set up a folder or Build from source: show What Helios found at once, with the one tick that approves it
            }
        }

        await LoadAsync(ct);
        if (Editing is null && Provider is null) Provider = Options.FirstOrDefault()?.Id;
        FillAbout();
        return Page();
    }

    /// <summary>
    /// Reads the build in the app folder (in the background when it is big, with the same progress bar as saving) so the page can show it for approval.
    /// A small app is done at once.
    /// </summary>
    private async Task ReviewAsync(CancellationToken ct)
    {
        if (library.CheckFolder(FolderPath) is not { Error: null, Path: { } root } || !System.IO.File.Exists(Path.Combine(root, BundleValidator.ManifestFile))) return;
        var dataRoot = string.IsNullOrWhiteSpace(DataFolder) ? null : library.CheckFolder(DataFolder, "data folder").Path;
        var check = checks.StartOrGet(root, LibraryService.ReviewSignature(root, dataRoot), dataRoot);
        if (check.IsRunning) check = await checks.WaitAsync(check, checks.QuickWait, ct);
        if (check.IsRunning) Checking = check;
        else if (check.Result is { } gate && gate.Outcome != GateOutcome.Invalid) BuildToApprove = gate;
        else if (check.Result is { } invalid) Error = "The app folder is not a valid build. " + invalid.Report.Describe(4);
        else if (check.Message is { } message) Error = message;
    }

    public async Task<IActionResult> OnPostSaveAsync(CancellationToken ct)
    {
        if (Id is int editedId && AboutShown && await RewriteBuildAsync(editedId, ct) is { } rewriting) return rewriting;

        // Reading every file of a big app takes a while, so it runs in the background. A small app finishes within the wait and goes straight on.
        if (UseAppFolder && library.CheckFolder(FolderPath) is { Error: null, Path: { } root } && System.IO.File.Exists(Path.Combine(root, BundleValidator.ManifestFile)))
        {
            var dataRoot = string.IsNullOrWhiteSpace(DataFolder) ? null : library.CheckFolder(DataFolder, "data folder").Path;
            var check = checks.StartOrGet(root, LibraryService.ReviewSignature(root, dataRoot), dataRoot);
            if (check.IsRunning) check = await checks.WaitAsync(check, checks.QuickWait, ct);
            if (check.IsRunning)
            {
                Checking = check;
                if (Id is int editingId) Editing = (await library.FindItemAsync(editingId, ct))?.Item;
                await LoadAsync(ct);
                return Page();
            }
        }

        // One tick covers both: when the form shows a build's fingerprint, ticking "I approve this build ... and I have the right to host this app" approves exactly that fingerprint.
        var approve = ApproveBuild || (Operator && !string.IsNullOrWhiteSpace(Fingerprint));
        var result = await library.SaveAppAsync(Id, new AppForm(Name, Category, FolderPath, UseAppFolder, Provider, Operator, approve, Fingerprint, DataFolder, Outside), User.UserId(), ct);
        if (result.Id is int saved)
        {
            await audit.OkAsync(User.Identity!.Name, AuditAreas.Library, result.Changed ? "Changed an app" : "Added an app", result.AuditDetails);
            TempData["Message"] = result.Changed ? $"{Name?.Trim()} was saved." : $"{Name?.Trim()} was added to the library. Helios only remembers where it is.";
            return RedirectToPage("/Admin/Library/Index");
        }

        Error = result.Error;
        BuildToApprove = result.BuildToApprove;
        if (Id is int id) Editing = (await library.FindItemAsync(id, ct))?.Item;
        await LoadAsync(ct);
        return Page();
    }

    /// <summary>How far the check has got, for the page to show. Admin-only like the rest of the page; the id is random, not the folder.</summary>
    public IActionResult OnGetProgress(string check)
    {
        var found = checks.Find(check);
        if (found is null) return new JsonResult(new { phase = "gone", done = 0L, total = 0L });
        return new JsonResult(new { phase = found.Phase.ToString().ToLowerInvariant(), done = found.BytesDone, total = found.BytesTotal, message = found.Message });
    }

    public IActionResult OnPostStopCheck(string check)
    {
        checks.Cancel(check);
        TempData["Message"] = "The check was stopped. Nothing was saved.";
        return Id is int editing ? RedirectToPage(new { id = editing }) : RedirectToPage();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Categories = await categoryService.NamesAsync(ct);
        Options = await library.RunsWithOptionsAsync(ct);
        LoadBuildInfo();
    }

    /// <summary>Reads what is in the app folder (when it is one Helios may read): its build.json, and for Edit what is there to choose from.</summary>
    private void LoadBuildInfo()
    {
        if (library.CheckFolder(FolderPath) is not { Error: null, Path: { } root }) return;
        var hasManifest = System.IO.File.Exists(Path.Combine(root, BundleValidator.ManifestFile));
        NeedsSetUp = !hasManifest;
        if (!hasManifest) return;
        Current = builds.Manifest(root)?.Manifest;
        if (Editing is not null && Current is not null) Found = FolderScan.Scan(root);
    }

    /// <summary>Puts the build's current values in the About the build fields, unless the form already sent its own (an error brought the page back).</summary>
    private void FillAbout()
    {
        if (Current is not { } m || AboutShown) return;
        (Version, Publisher, License, TermsUrl, SourceUrl, Entry) = (m.Version, m.Publisher, m.License.Id, m.License.TermsUrl, m.License.SourceUrl, m.Entry);
        Wasm = m.Builds.FirstOrDefault()?.File;
        Notices = m.Notices;
        Network = string.Join(", ", m.Network);
        Arguments = m.Arguments is { Count: > 0 } a ? string.Join(" ", a) : null;
    }

    private static string? Norm(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    private static string[] Words(string? text, params char[] separators) => (text ?? "").Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Edit changed the build's own values: they are written to <c>build.json</c> again (every file is read and checksummed, with the same progress as setting a folder up), and the new
    /// fingerprint is then approved on the review. The name and category are saved now, so they are not lost while that runs. Returns null when nothing about the build changed.
    /// </summary>
    private async Task<IActionResult?> RewriteBuildAsync(int id, CancellationToken ct)
    {
        var item = (await library.FindItemAsync(id, ct))?.Item;
        if (item is null || !UseAppFolder || library.CheckFolder(FolderPath) is not { Error: null, Path: { } root } || !string.Equals(item.AppFolder, root, LibraryPaths.Comparison)) return null;
        if (builds.Manifest(root)?.Manifest is not { } m) return null;

        var changed = Norm(Version) != Norm(m.Version) || Norm(Publisher) != Norm(m.Publisher) || Norm(License) != Norm(m.License.Id) || Norm(TermsUrl) != Norm(m.License.TermsUrl)
                      || Norm(SourceUrl) != Norm(m.License.SourceUrl) || Norm(Entry) != Norm(m.Entry) || (Norm(Wasm) is not null && Norm(Wasm) != Norm(m.Builds.FirstOrDefault()?.File))   // choosing no WebAssembly file never takes away the one the build already has || Norm(Notices) != Norm(m.Notices)
                      || !Words(Network, ',', ';', ' ').SequenceEqual(m.Network) || !Words(Arguments, ' ').SequenceEqual(m.Arguments ?? []);
        if (!changed) return null;

        Editing = item;
        var found = FolderScan.Scan(root);
        var form = new PackForm(root, m.Name, Version ?? "", Publisher, SourceUrl, License ?? "", TermsUrl, Entry ?? "", Wasm, Notices, Network, Arguments, id, string.Join(",", OutsideNow.Options), BundleManifest.FilesDigest(m.Files));   // the options chosen in this Edit ride along, to be approved with the new build
        var problem = PackJobs.Problem(form, found) ?? await library.UpdateDetailsAsync(id, Name, Category, ct) ?? packs.Start(form, User.Identity!.Name);
        if (problem is null) return RedirectToPage("/Admin/Library/Build");

        Error = problem;
        await LoadAsync(ct);
        return Page();
    }
}
