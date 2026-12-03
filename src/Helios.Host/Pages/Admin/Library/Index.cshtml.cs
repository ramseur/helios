// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library;

/// <summary>Admin-only: the apps in the library, each with its folder, what runs it and its status.</summary>
public sealed class IndexModel(LibraryService library, Helios.Host.Audit.AuditLog audit, AppCompression compression, BuildCache builds, DownloadSettingsStore downloads) : PageModel
{
    public IReadOnlyList<ItemRow> Apps { get; private set; } = [];

    /// <summary>What each app takes: its size on disk, the most it can keep on a device, and the compressed copies Helios keeps for it on this computer.</summary>
    public sealed record AppSizes(long? OnDisk, long? MostKept, long CopiesHere);

    public AppSizes SizesOf(ItemRow row)
    {
        var build = row.Item.RunsWith == Helios.Domain.RunsWith.AppFolder ? builds.Manifest(row.Item.AppFolder) : null;
        return new(KeptEstimate.AppSize(build), downloads.Current.KeepInBrowsers ? KeptEstimate.MostKept(build) : null, compression.UsageOf(row.Item.AppFolder));
    }

    public static string Size(long bytes) => KeptEstimate.Text(bytes);

    public async Task OnGetAsync(CancellationToken ct)
    {
        Apps = await library.ListItemsAsync(ct);
    }

    /// <summary>Checks an app now (its build against the approved fingerprint, or that its folder is there) and saves the result on the app.</summary>
    public async Task<IActionResult> OnPostCheckAsync(int id, CancellationToken ct)
    {
        var result = await library.CheckAppAsync(id, ct);
        if (result is null) { TempData["Error"] = "That app isn't in the library."; return RedirectToPage(); }

        var name = (await library.FindItemAsync(id, ct))?.Item.Name;
        if (!result.Value.Passed)
            await audit.WarnAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Library, "An app check failed", $"{name}: {result.Value.Message}");
        TempData[result.Value.Passed ? "Message" : "Error"] = $"{name}: {result.Value.Message}";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRemoveAsync(int id, CancellationToken ct)
    {
        var found = (await library.FindItemAsync(id, ct))?.Item;
        var name = found?.Name;
        var removed = await library.RemoveItemAsync(id, ct);
        if (removed && found is not null) compression.Forget(found.AppFolder);   // its compressed copies go with it
        if (removed) await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Library, "Removed an app", name);
        TempData["Message"] = removed
            ? "App removed from the library. No files were touched."
            : "That app isn't in the library.";
        return RedirectToPage();
    }
}
