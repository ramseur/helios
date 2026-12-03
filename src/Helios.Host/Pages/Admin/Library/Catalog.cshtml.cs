// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library;

/// <summary>Admin-only: the apps Helios offers to add. Helios downloads and checks each itself; nothing is added until an admin approves it.</summary>
public sealed class CatalogModel(CatalogService catalog, CatalogDownloads downloads, LibraryService library, SampleApps samples, Helios.Host.Audit.AuditLog audit) : PageModel
{
    public IReadOnlyList<CatalogEntry> Entries { get; private set; } = [];
    public SampleOffer? Sample { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        Entries = await catalog.ListAsync(ct);
        Sample = samples.HeliosCheck();
    }

    public static string Size(long bytes) => KeptEstimate.Text(bytes);

    public IEnumerable<string> Categories => Entries.Select(e => e.Item.Category).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);

    /// <summary>Starts downloading an app. The files are checked as they arrive; the admin approves on the next page.</summary>
    public async Task<IActionResult> OnPostAddAsync(string id, CancellationToken ct)
    {
        var item = catalog.Find(id);
        if (item is null || item.IsLocal) { TempData["Error"] = "That app isn't in the Catalog."; return RedirectToPage(); }
        if ((await catalog.ListAsync(ct)).FirstOrDefault(e => e.Item.Id == item.Id)?.Status == CatalogStatus.Added) { TempData["Error"] = $"{item.AppName} is already in the library."; return RedirectToPage(); }

        // Pressing Add again for the app that is already downloading just goes back to it.
        if (downloads.Current is { } current && string.Equals(current.ItemId, item.Id, StringComparison.OrdinalIgnoreCase) && current.Phase is CatalogPhase.Downloading or CatalogPhase.Checked)
            return RedirectToPage("/Admin/Library/CatalogAdd", new { id = item.Id });

        if (downloads.Start(item, User.Identity!.Name) is { } problem) { TempData["Error"] = problem; return RedirectToPage(); }
        return RedirectToPage("/Admin/Library/CatalogAdd", new { id = item.Id });
    }

    /// <summary>Adds the Helios Check test app: it is Helios's own, open-licensed work, and the admin presses the button knowing its fingerprint.</summary>
    public async Task<IActionResult> OnPostAddSampleAsync(CancellationToken ct)
    {
        var offer = samples.HeliosCheck();
        if (offer is null) { TempData["Error"] = "The Helios Check test app isn't available on this host."; return RedirectToPage(); }

        var result = await library.SaveAppAsync(null, new AppForm(offer.Name, "App", offer.Folder, UseAppFolder: true, Provider: null, OperatorStated: true, ApproveBuild: true, offer.Fingerprint),
            Helios.Host.Auth.HeliosClaims.UserId(User), ct);
        if (result.Id is null) { TempData["Error"] = result.Error ?? "It couldn't be added."; return RedirectToPage(); }

        await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Library, "Added the Helios Check test app", result.AuditDetails);
        TempData["Message"] = "Helios Check was added. Open it from the Library, state that you may host it when asked, and it shows what this browser and host can do.";
        return RedirectToPage();
    }
}
