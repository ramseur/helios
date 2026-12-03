// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Helios.Host.Pages;

/// <summary>The one-time page where the first admin is created. Once an admin exists it is no longer reachable.</summary>
[EnableRateLimiting("login")]
public sealed class SetupModel(AccountService accounts, Helios.Host.Audit.AuditLog audit, SetupCode setupCode) : PageModel
{
    [BindProperty] public SetupInput Input { get; set; } = new();

    /// <summary>Setting up needs the one-time code in the data folder's setup-code.txt.</summary>
    public bool NeedsCode => SetupCode.RequiredFor(HttpContext.Connection.RemoteIpAddress);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await accounts.IsSetUpAsync(ct)) return RedirectToPage("/Login");
        if (NeedsCode) setupCode.Ensure();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (NeedsCode)
        {
            setupCode.Ensure();
            if (!setupCode.Matches(Input.SetupCode))
            {
                ModelState.AddModelError(string.Empty, "That setup code isn't right. Open setup-code.txt in Helios's data folder, on the PC where it runs, and copy the code from there.");
                Input.Password = null; Input.ConfirmPassword = null; // never send a password back to the browser
                return Page();
            }
        }

        if (Input.Password != Input.ConfirmPassword)
        {
            ModelState.AddModelError(string.Empty, "The two passwords don't match. Type the same password in both boxes.");
            Input.Password = null; Input.ConfirmPassword = null; // never send a password back to the browser
            return Page();
        }

        var result = await accounts.CreateFirstAdminAsync(Input.UserName, Input.Password, Input.AcceptTerms, ct);
        if (result.Failure == AccountFailure.Conflict) return RedirectToPage("/Login");
        if (!result.Succeeded)
        {
            this.AddAccountErrors(result);
            Input.Password = null; Input.ConfirmPassword = null; // never send a password back to the browser
            return Page();
        }

        setupCode.Clear();
        await audit.OkAsync(result.User!.UserName, Helios.Domain.AuditAreas.Users, "Set up this host", "Created the first admin account");
        await audit.OkAsync(result.User.UserName, Helios.Domain.AuditAreas.Legal, "Accepted the Legal Notice", $"Version {Helios.Domain.LegalNotice.CurrentVersion} (first setup)");
        await HttpContext.SignInHeliosAsync(result.User!, termsAccepted: true);
        return RedirectToPage("/Index");
    }

    public sealed class SetupInput
    {
        public string? SetupCode { get; set; }
        public string? UserName { get; set; }
        public string? Password { get; set; }
        public string? ConfirmPassword { get; set; }
        public bool AcceptTerms { get; set; }
    }
}
