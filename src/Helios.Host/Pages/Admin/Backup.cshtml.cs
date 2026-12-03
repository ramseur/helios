// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin;

/// <summary>Admin-only: downloads a backup of Helios's data. Everything under /Admin is already admin-only.</summary>
public sealed class BackupModel(BackupService backups) : PageModel
{
    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var (zip, name) = await backups.CreateAsync(ct);
        Response.Headers.CacheControl = "no-store";
        return File(zip, "application/zip", name);
    }
}
