// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Account;

/// <summary>Shown to a signed-in person who hasn't accepted the current Legal Notice (first sign-in, or after it changed).</summary>
public sealed class TermsModel(AccountService accounts, Helios.Host.Audit.AuditLog audit) : PageModel
{
    [BindProperty] public bool Accept { get; set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) =>
        await accounts.HasAcceptedCurrentTermsAsync(User.UserId(), ct) ? RedirectToPage("/Index") : Page();

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var result = await accounts.AcceptTermsAsync(User.UserId(), Accept, ct);
        if (!result.Succeeded)
        {
            this.AddAccountErrors(result, prefix: string.Empty);
            return Page();
        }

        await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Legal, "Accepted the Legal Notice", $"Version {Helios.Domain.LegalNotice.CurrentVersion}");
        return RedirectToPage("/Index"); // sends them on to choosing a password if that is still owed
    }
}
