// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Domain;
using Helios.Host.Auth;
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library;

/// <summary>
/// Admin-only: adding an app from the Catalog. Helios downloads every file itself (progress and Cancel), checks each against the checksum shipped with it, and then shows
/// the build it found. Nothing is added until the admin approves exactly that build and states the right to host it.
/// </summary>
public sealed class CatalogAddModel(CatalogService catalog, CatalogDownloads downloads, LibraryService library, CategoryService categories, Helios.Host.Audit.AuditLog audit) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? Id { get; set; }
    [BindProperty] public string? Category { get; set; }
    [BindProperty] public bool Operator { get; set; }
    [BindProperty] public string? Fingerprint { get; set; }

    /// <summary>The outside access the admin approves with the build, by option id. It starts as what the catalog says the app needs; the admin can untick any of it.</summary>
    [BindProperty] public Dictionary<string, string> Outside { get; set; } = [];

    public OutsideChoices OutsideNow => OutsideChoices.FromForm(Outside);

    public CatalogItem? Item { get; private set; }
    public CatalogJob? Job { get; private set; }
    public GateResult? Found { get; private set; }
    public FolderFinding? Folder { get; private set; }
    public IReadOnlyList<string> Categories { get; private set; } = [];
    public long? FreeBytes { get; private set; }
    public string? Error { get; private set; }
    public string TargetFolder => downloads.FolderOf(Item!.Id);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct)) return RedirectToPage("/Admin/Library/Catalog");
        return Page();
    }

    public async Task<IActionResult> OnPostApproveAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct)) return RedirectToPage("/Admin/Library/Catalog");
        if (Job is not { Phase: CatalogPhase.Checked, Folder: { } folder }) { Error = "There is nothing downloaded to approve."; return Page(); }

        // The fingerprint approved is the build found here, joined with the outside access ticked on the form, worked out now from what is on disk.
        var approval = Found is { ApprovalFingerprint: { } found } ? OutsideNow.ApprovalFor(found) : null;
        var result = await library.SaveAppAsync(null, new AppForm(Item!.AppName, Category, folder, UseAppFolder: true, Provider: null, Operator, ApproveBuild: Operator, approval, Outside: Outside), User.UserId(), ct);
        if (result.Id is not null)
        {
            downloads.Done(Item.Id);
            await audit.OkAsync(User.Identity!.Name, AuditAreas.Library, "Added an app from the Catalog", result.AuditDetails);
            TempData["Message"] = $"{Item.AppName} was added to the library.";
            return RedirectToPage("/Admin/Library/Index");
        }

        Error = result.Error ?? "Tick the box to approve this build and state that you have the right to host it.";
        await LoadAsync(ct);
        return Page();
    }

    public IActionResult OnPostCancel()
    {
        downloads.Cancel();
        return RedirectToPage(new { id = Id });
    }

    /// <summary>Throws away what was downloaded and goes back to the Catalog.</summary>
    public IActionResult OnPostDiscard()
    {
        // The app named by the page's address; if the address somehow lacks it, the download that is waiting (there is only ever one).
        var id = Id ?? downloads.Current?.ItemId;
        if (id is not null) downloads.Discard(id);
        return RedirectToPage("/Admin/Library/Catalog");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        Item = catalog.Find(Id);
        if (Item is null || Item.IsLocal) return false;
        Job = downloads.Current is { } job && string.Equals(job.ItemId, Item.Id, StringComparison.OrdinalIgnoreCase) ? job : null;
        if (Job is null) return false;

        Categories = await categories.NamesAsync(ct);
        Category ??= await categories.NormalizeAsync(Item.Category, ct);
        if (Request.Method == "GET" && Outside.Count == 0) foreach (var need in Item.Helios.Needs ?? []) Outside[need] = OutsideChoices.On;
        FreeBytes = downloads.FreeBytes();
        if (Job.Phase == CatalogPhase.Checked && Job.Folder is { } folder)
        {
            var gate = BundleGate.Check(folder, null);
            if (gate.Outcome == GateOutcome.Invalid) Error = "The downloaded app is not a valid build. " + gate.Report.Describe(4);
            else { Found = gate; Fingerprint = gate.ApprovalFingerprint; }
            Folder = FolderScan.Scan(folder);
        }

        return true;
    }

    public static string Size(long bytes) => KeptEstimate.Text(bytes);
}
