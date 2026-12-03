// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace Helios.Host.Pages;

[EnableRateLimiting("login")]
public sealed class LoginModel(AccountService accounts, Helios.Host.Audit.AuditLog audit) : PageModel
{
    [BindProperty] public LoginInput Input { get; set; } = new();
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await accounts.IsSetUpAsync(ct)) return RedirectToPage("/Setup");
        return User.Identity?.IsAuthenticated == true ? RedirectToPage("/Index") : Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var user = await accounts.VerifyLoginAsync(Input.UserName, Input.Password, ct);
        if (user is null)
        {
            await audit.BadAsync(null, Helios.Domain.AuditAreas.SignIns, "Failed sign-in", $"User name \"{Helios.Host.Audit.AuditLog.Clean(Input.UserName, 40)}\", from {Helios.Host.Audit.ClientAddress.Describe(HttpContext.Connection.RemoteIpAddress)}");
            ModelState.AddModelError(string.Empty, "Invalid user name or password.");
            Input.Password = null;
            return Page();
        }

        await HttpContext.SignInHeliosAsync(user, await accounts.HasAcceptedCurrentTermsAsync(user.Id, ct));
        await audit.OkAsync(user.UserName, Helios.Domain.AuditAreas.SignIns, "Signed in", $"From {Helios.Host.Audit.ClientAddress.Describe(HttpContext.Connection.RemoteIpAddress)}");

        // Only ever go back to a page on this site; the pages themselves send people to any step they still owe.
        return Url.IsLocalUrl(ReturnUrl) ? LocalRedirect(ReturnUrl!) : RedirectToPage("/Index");
    }

    public sealed class LoginInput
    {
        public string? UserName { get; set; }
        public string? Password { get; set; }
    }
}
