// SPDX-License-Identifier: BUSL-1.1
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Features;

namespace Helios.Host.Auth;

/// <summary>
/// How the sign-in cookie is named and how long it lives.
/// Over HTTPS the name starts with <c>__Host-</c>: a browser then accepts it only if it is Secure, for exactly this host (no Domain) and the whole site (Path=/),
/// and refuses to let a plain-HTTP page or another sub-domain set or replace it. Over plain HTTP (localhost) that prefix can't be used, so the name is plain.
/// A session also ends 30 days after sign-in however often it is used (the cookie itself slides for 7 days of not being used).
/// </summary>
public static class SessionCookie
{
    public const string Name = "helios.session";
    public const string HostPrefix = "__Host-";
    public static readonly TimeSpan MostDays = TimeSpan.FromDays(30);
    public const string StartedKey = "helios.started";

    /// <summary>True for the plain name and the prefixed one, and the extra pieces a long cookie is split into.</summary>
    public static bool IsSessionCookie(string cookieName) =>
        cookieName.StartsWith(Name, StringComparison.Ordinal) || cookieName.StartsWith(HostPrefix + Name, StringComparison.Ordinal);

    /// <summary>When the person signed in, as it was written into the cookie. Null for a cookie without it (made before this rule), which counts as expired.</summary>
    public static DateTimeOffset? StartedAt(IDictionary<string, string?> items) =>
        items.TryGetValue(StartedKey, out var text) && long.TryParse(text, out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    public static bool Expired(IDictionary<string, string?> items, DateTimeOffset now) => StartedAt(items) is not { } started || now - started > MostDays;
}

/// <summary>Gives the session cookie its <c>__Host-</c> name on HTTPS visits and its plain name otherwise.</summary>
public sealed class SessionCookieManager : ICookieManager
{
    private readonly ChunkingCookieManager _inner = new();

    private static string NameFor(HttpContext context, string key) =>
        key == SessionCookie.Name && context.Request.IsHttps ? SessionCookie.HostPrefix + key : key;

    public string? GetRequestCookie(HttpContext context, string key) => _inner.GetRequestCookie(context, NameFor(context, key));

    public void AppendResponseCookie(HttpContext context, string key, string? value, CookieOptions options) =>
        _inner.AppendResponseCookie(context, NameFor(context, key), value, options);

    public void DeleteCookie(HttpContext context, string key, CookieOptions options) =>
        _inner.DeleteCookie(context, NameFor(context, key), options);
}
