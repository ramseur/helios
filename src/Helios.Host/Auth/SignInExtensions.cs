// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Helios.Host.Auth;

public static class SignInExtensions
{
    /// <summary>Starts (or refreshes) the person's session cookie with claims built from the database row.</summary>
    public static Task SignInHeliosAsync(this HttpContext http, HostUser user, bool termsAccepted) =>
        http.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            HeliosClaims.Build(user, termsAccepted),
            // The start is kept in the cookie so a session ends 30 days after sign-in however often it is used (see SessionCookie), and the browser it
            // was made in, so it works in no other (see BrowserBinding).
            new AuthenticationProperties(new Dictionary<string, string?>
            {
                [SessionCookie.StartedKey] = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().ToUnixTimeSeconds().ToString(),
                [BrowserBinding.ItemKey] = BrowserBinding.Hash(BrowserBinding.Ensure(http)),
            }) { IsPersistent = true });

    public static Task SignOutHeliosAsync(this HttpContext http) =>
        http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
