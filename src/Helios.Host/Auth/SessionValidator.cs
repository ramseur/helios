// SPDX-License-Identifier: BUSL-1.1
using System.Security.Claims;
using Helios.Data;
using Helios.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace Helios.Host.Auth;

public static class SessionValidator
{
    /// <summary>
    /// Runs on every request with a session cookie. Rejects the session if it was made in another browser (see <see cref="BrowserBinding"/>), the user
    /// was deleted or changed their password, and refreshes role and terms status so changes apply immediately.
    /// </summary>
    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal;
        if (principal is null || !int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            await Reject(context);
            return;
        }

        if (SessionCookie.Expired(context.Properties.Items, context.HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow())
            || !BrowserBinding.Matches(context.HttpContext, context.Properties.Items))
        {
            await Reject(context);
            return;
        }

        // The person and whether they have accepted the current notice: this runs on every request, so it is read once and remembered for a few seconds (UserSnapshotCache),
        // and forgotten the moment anything about a person is saved, so a role change, a new password, signing out everywhere or a removal still applies on the next request.
        var cache = context.HttpContext.RequestServices.GetRequiredService<UserSnapshotCache>();
        if (!cache.TryGet(userId, out var user, out var terms))
        {
            var version = cache.Version;
            var db = context.HttpContext.RequestServices.GetRequiredService<HeliosDbContext>();
            var found = await db.Users.AsNoTracking().Where(u => u.Id == userId)
                .Select(u => new { User = u, Terms = db.TermsAcceptances.Any(t => t.UserId == u.Id && t.LegalVersion == LegalNotice.CurrentVersion) })
                .SingleOrDefaultAsync();
            if (found is null) { await Reject(context); return; }
            (user, terms) = (found.User, found.Terms);
            cache.Add(userId, user, terms, version);
        }

        if (user.SecurityStamp != principal.FindFirstValue(HeliosClaims.Stamp))
        {
            await Reject(context);
            return;
        }

        context.ReplacePrincipal(HeliosClaims.Build(user, terms));
    }

    private static async Task Reject(CookieValidatePrincipalContext context)
    {
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }
}
