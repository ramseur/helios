// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Account;

/// <summary>Choose a password: required for accounts that still have a starter password, available to everyone else.</summary>
[Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("login")] // guessing the current password is slowed like guessing at sign-in
public sealed class PasswordModel(AccountService accounts, Helios.Host.Audit.AuditLog audit) : PageModel
{
    [BindProperty] public PasswordInput Input { get; set; } = new();

    public bool MustChange => User.Is(HeliosClaims.MustChange);

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (Input.NewPassword != Input.ConfirmPassword)
            ModelState.AddModelError("Input.ConfirmPassword", "The two new passwords don't match.");

        if (ModelState.IsValid)
        {
            var result = await accounts.ChangePasswordAsync(User.UserId(), Input.NewPassword, Input.CurrentPassword, ct);
            if (result.Succeeded)
            {
                // Keep this session alive with the new security stamp; the person's other sessions end.
                await HttpContext.SignInHeliosAsync(result.User!, await accounts.HasAcceptedCurrentTermsAsync(result.User!.Id, ct));
                await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Users, "Changed their password");
                TempData["Message"] = "Your password was changed. Any other devices you were signed in on have been signed out.";
                return RedirectToPage("/Index");
            }

            this.AddAccountErrors(result);
        }

        Input = new PasswordInput();
        return Page();
    }

    public sealed class PasswordInput
    {
        public string? CurrentPassword { get; set; }
        public string? NewPassword { get; set; }
        public string? ConfirmPassword { get; set; }
    }
}
