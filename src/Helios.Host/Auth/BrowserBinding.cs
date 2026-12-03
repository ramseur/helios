// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using System.Text;

namespace Helios.Host.Auth;

/// <summary>
/// Ties each sign-in to the browser it was made in, so a sign-in cookie planted from somewhere else is refused.
/// <para>
/// Why: when apps share the portal's host on ports of their own, browsers treat the host as one place for cookies (ports do not count), so an app's
/// script could write a sign-in cookie for the portal: its author's own, to get the person working inside the author's account ("login fixation").
/// It can't read the person's cookies (they are HttpOnly), and the portal refuses requests an app starts, but writing is still possible.
/// </para>
/// <para>
/// How: every browser that visits the portal gets a random, HttpOnly <c>helios.browser</c> cookie (<c>__Host-</c> over HTTPS), and each sign-in records a
/// hash of it. A sign-in is accepted only with the browser cookie it was made with. A script can't overwrite an HttpOnly cookie, so a planted sign-in
/// carries the wrong browser and is refused. What is left (written up in doc/security-review.md): a browser that has never visited the portal has no
/// browser cookie yet, and a script that floods the browser's cookie store can push the real one out first; both only ever sign the person in to the
/// author's account, never into the person's own, and the portal shows who is signed in on every page.
/// </para>
/// </summary>
public static class BrowserBinding
{
    public const string Name = "helios.browser";
    public const string ItemKey = "helios.browser";
    private const string Current = "Helios.BrowserBinding";
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(400); // the longest browsers keep a cookie

    private static string CookieName(HttpContext context) => context.Request.IsHttps ? SessionCookie.HostPrefix + Name : Name;

    /// <summary>This browser's value: the one it sent, or a new one (sent back with this response) if it has none or sent something malformed.</summary>
    public static string Ensure(HttpContext context)
    {
        if (context.Items[Current] is string known) return known;
        var sent = context.Request.Cookies[CookieName(context)];
        if (sent is null || !IsWellFormed(sent))
        {
            sent = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            context.Response.Cookies.Append(CookieName(context), sent, new CookieOptions
            {
                HttpOnly = true, Secure = context.Request.IsHttps, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true,
                Expires = DateTimeOffset.UtcNow + Lifetime,
            });
        }
        context.Items[Current] = sent;
        return sent;
    }

    /// <summary>What a sign-in records: a hash, so the cookie's value is not copied into the sign-in cookie.</summary>
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>True when this request comes from the browser the sign-in was made in.</summary>
    public static bool Matches(HttpContext context, IDictionary<string, string?> items)
    {
        if (!items.TryGetValue(ItemKey, out var recorded) || recorded is null) return false; // a sign-in made before this rule: signed in again once
        var sent = context.Request.Cookies[CookieName(context)];
        return sent is not null && IsWellFormed(sent)
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(sent)), Encoding.ASCII.GetBytes(recorded));
    }

    private static bool IsWellFormed(string value) => value.Length == 43 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Gives every portal visitor a browser cookie, so one exists before any app could try to plant a sign-in.</summary>
    public static IApplicationBuilder UseBrowserBinding(this IApplicationBuilder app) =>
        app.Use(async (context, next) => { Ensure(context); await next(); });
}
