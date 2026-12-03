// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Account;

public sealed class LogoutModel(Helios.Host.Audit.AuditLog audit) : PageModel
{
    // Signing out changes state, so it only happens on a POST (with the forgery token the form adds).
    public IActionResult OnGet() => RedirectToPage("/Index");

    public async Task<IActionResult> OnPostAsync()
    {
        if (User.Identity?.IsAuthenticated == true) await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.SignIns, "Signed out");
        await HttpContext.SignOutHeliosAsync();
        return RedirectToPage("/Login");
    }
}
