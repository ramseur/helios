// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Auth;
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Library;

/// <summary>Admin-only: who has stated they own or license one app, who hasn't yet, and Revoke (which asks that person again).</summary>
public sealed class StatementsModel(LibraryService library, StatementService statements, Helios.Host.Audit.AuditLog audit) : PageModel
{
    [BindProperty(SupportsGet = true)] public int Id { get; set; }

    public ItemRow? App { get; private set; }
    public string? OperatorName { get; private set; }
    public IReadOnlyList<PersonStatement> People { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        App = await library.FindItemAsync(Id, ct);
        if (App is null) return NotFound();
        People = await statements.ForAppAsync(Id, ct);
        OperatorName = People.FirstOrDefault(p => p.UserId == App.Item.OperatorUserId)?.UserName;
        return Page();
    }

    public async Task<IActionResult> OnPostRevokeAsync(int statementId, CancellationToken ct)
    {
        var revoked = await statements.RevokeAsync(statementId, Id, User.UserId(), ct);
        if (revoked is null) TempData["Error"] = "That statement isn't active for this app.";
        else
        {
            await audit.OkAsync(User.Identity!.Name, AuditAreas.Apps, "Revoked a statement", $"{revoked.UserName}'s statement for {revoked.AppName}");
            TempData["Message"] = $"Revoked. Helios will ask {revoked.UserName} again before they next open {revoked.AppName}.";
        }
        return RedirectToPage(new { id = Id });
    }
}
