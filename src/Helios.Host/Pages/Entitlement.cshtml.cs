// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Auth;
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages;

/// <summary>Before a person first opens an app: they state that they own or license it. Asked once per app; Helios records it and can't check it.</summary>
public sealed class EntitlementModel(LibraryService library, StatementService statements, Helios.Host.Audit.AuditLog audit, AppOpener opener) : PageModel
{
    [BindProperty(SupportsGet = true)] public int AppId { get; set; }
    [BindProperty] public bool Owns { get; set; }

    public ItemRow? App { get; private set; }
    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        App = await library.FindItemAsync(AppId, ct);
        if (App is null) return NotFound();
        if (await statements.HasActiveAsync(AppId, User.UserId(), ct)) return RedirectToPage("/Index", new { appId = AppId });
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        App = await library.FindItemAsync(AppId, ct);
        if (App is null) return NotFound();
        if (!Owns)
        {
            Error = $"Tick that you own or license {App.Item.Name} to open it.";
            return Page();
        }

        if (await statements.StateAsync(AppId, User.UserId(), ct))
            await audit.OkAsync(User.Identity!.Name, AuditAreas.Apps, "Stated they own or license an app", $"{App.Item.Name} (Legal Notice {LegalNotice.CurrentVersion})");

        // "Confirm and open" opens the app: the person goes straight to it, not back to the Library.
        var opened = await opener.OpenAsync(User.UserId(), User.Identity!.Name, AppId, ct);
        if (opened.Outcome == OpenOutcome.Opened) return RedirectToPage("/Launch");
        if (opened.Outcome == OpenOutcome.NotOpenable) TempData["Error"] = $"{App.Item.Name} can't be opened right now.";
        return RedirectToPage("/Index", new { appId = AppId });
    }
}
