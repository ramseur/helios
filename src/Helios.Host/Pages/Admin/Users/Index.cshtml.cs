// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Users;

/// <summary>Admin-only account management: list, add, remove. Deliberately minimal for now.</summary>
public sealed class IndexModel(AccountService accounts, Helios.Host.Audit.AuditLog audit) : PageModel
{
    [BindProperty] public NewUserInput Input { get; set; } = new();

    public IReadOnlyList<UserSummary> Users { get; private set; } = [];

    /// <summary>True after a failed add, so the page reopens the dialog with the reason showing.</summary>
    public bool ReopenAddDialog { get; private set; }

    public async Task OnGetAsync(CancellationToken ct) => Users = await accounts.ListUsersAsync(ct);

    public async Task<IActionResult> OnPostAddAsync(CancellationToken ct)
    {
        var isAdmin = string.Equals(Input.Role, "admin", StringComparison.OrdinalIgnoreCase);   // anything else is a member
        var result = await accounts.CreateUserAsync(Input.UserName, Input.Password, isAdmin, ct);
        if (result.Succeeded)
        {
            var role = isAdmin ? "admin" : "member";
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Users, "Added a user", $"{result.User!.UserName} ({role}), starter password set");
            TempData["Message"] = $"Added {result.User!.UserName} as {(isAdmin ? "an admin" : "a member")}. Give them the starter password in person; they choose their own at first sign-in.";
            return RedirectToPage();
        }

        this.AddAccountErrors(result);
        Input.Password = null;
        Users = await accounts.ListUsersAsync(ct);
        ReopenAddDialog = true;
        return Page();
    }

    public async Task<IActionResult> OnPostRemoveAsync(int id, CancellationToken ct)
    {
        var result = await accounts.RemoveUserAsync(id, User.UserId(), ct);
        if (result.Succeeded) await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Users, "Removed a user", result.User!.UserName);
        if (result.Succeeded) TempData["Message"] = "The user was removed and signed out.";
        else TempData["Error"] = result.Message;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRoleAsync(int id, bool admin, CancellationToken ct)
    {
        var result = await accounts.SetAdminAsync(id, admin, User.UserId(), ct);
        if (result.Succeeded) await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Users, "Changed a role", $"{result.User!.UserName} is now {(admin ? "an admin" : "a member")}");
        if (result.Succeeded) TempData["Message"] = $"{result.User!.UserName} is now {(admin ? "an admin" : "a member")}.";
        else TempData["Error"] = result.Message;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostSignOutAsync(int id, CancellationToken ct)
    {
        var result = await accounts.SignOutEverywhereAsync(id, ct);
        if (result.Succeeded) await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.SignIns, "Signed someone out everywhere", result.User!.UserName);
        if (result.Succeeded) TempData["Message"] = $"{result.User!.UserName} was signed out on every device.";
        else TempData["Error"] = result.Message;
        return RedirectToPage();
    }

    public sealed class NewUserInput
    {
        public string? UserName { get; set; }
        public string? Password { get; set; }

        /// <summary>"member" (the default) or "admin".</summary>
        public string? Role { get; set; } = "member";
    }
}
