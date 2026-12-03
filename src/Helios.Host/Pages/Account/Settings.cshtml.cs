// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Auth;
using Helios.Host.Library;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Account;

/// <summary>Individual settings. For now it shows account facts and security links; preferences are a placeholder.</summary>
public sealed class SettingsModel(AccountService accounts, StatementService statements, Helios.Host.Audit.AuditLog audit) : PageModel
{
    public string UserName => User.Identity!.Name!;
    public bool IsAdmin => User.Is(HeliosClaims.IsAdmin);
    public TermsAcceptance? Acceptance { get; private set; }
    public string Theme { get; private set; } = "";
    public IReadOnlyList<StatementRow> Statements { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        Acceptance = await accounts.GetLatestAcceptanceAsync(User.UserId(), ct);
        Theme = await accounts.GetThemeAsync(User.UserId(), ct);
        Statements = await statements.ForPersonAsync(User.UserId(), ct);
    }

    /// <summary>Withdraws one of this person's own statements; Helios asks again before they next open that app.</summary>
    public async Task<IActionResult> OnPostWithdrawAsync(int statementId, CancellationToken ct)
    {
        var withdrawn = await statements.WithdrawAsync(statementId, User.UserId(), ct);
        if (withdrawn is null) TempData["Error"] = "That isn't one of your statements.";
        else
        {
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Apps, "Withdrew a statement", withdrawn.AppName);
            TempData["Message"] = $"Withdrawn. Helios will ask you again before you next open {withdrawn.AppName}.";
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostThemeAsync(string? theme, CancellationToken ct)
    {
        if (await accounts.SetThemeAsync(User.UserId(), theme, ct)) TempData["Message"] = "Saved.";
        else TempData["Error"] = "Choose one of the listed looks.";
        return RedirectToPage();
    }

    /// <summary>Ends every session this person has, including this one, and sends them to sign in.</summary>
    public async Task<IActionResult> OnPostSignOutEverywhereAsync(CancellationToken ct)
    {
        await accounts.SignOutEverywhereAsync(User.UserId(), ct);
        await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.SignIns, "Signed out everywhere", "Ended all their own sessions");
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToPage("/Login");
    }
}
