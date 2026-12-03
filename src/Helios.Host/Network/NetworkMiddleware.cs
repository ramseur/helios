// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.RegularExpressions;
using Helios.Host.Acme;

namespace Helios.Host.Network;

/// <summary>
/// Three jobs, in this order, for every request:
/// (1) behind a reverse proxy the admin has listed, believe its X-Forwarded-For, -Proto and -Host headers, so the sign-in and request limits see the real
/// visitor and a visit that came in over HTTPS counts as one; from anyone else those headers are ignored, so they cannot be used to pretend;
/// (2) if the admin turned it on, send plain-HTTP visits from other devices to the HTTPS address (never a visit to localhost on this PC, and never the
/// certificate authority's check, which has to be answered over HTTP);
/// (3) if the admin turned it on, tell browsers to use only HTTPS for this address.
/// </summary>
public sealed partial class NetworkMiddleware(
    RequestDelegate next,
    NetworkSettingsStore settings,
    CertificateStore certificates,
    HttpsOptions https,
    AcmeOptions acme)
{
    public const string HstsValue = "max-age=15552000"; // six months; no includeSubDomains and no preload on purpose

    [GeneratedRegex("^[A-Za-z0-9.\\-\\[\\]:]{1,255}$")]
    private static partial Regex PlainHost();

    public async Task InvokeAsync(HttpContext context)
    {
        var current = settings.Current;
        ApplyForwarded(context, settings.Proxies);

        var request = context.Request;
        if (current.RedirectToHttps && !request.IsHttps && https.Listening && certificates.Current is not null && !IsLocalVisit(context) && !IsAcmeCheck(context))
        {
            if (!PlainHost().IsMatch(request.Host.Host)) { context.Response.StatusCode = StatusCodes.Status400BadRequest; return; } // the address is written into a header
            var port = https.Port == 443 ? "" : ":" + https.Port;
            context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
            context.Response.Headers.Location = $"https://{request.Host.Host}{port}{request.PathBase}{request.Path}{request.QueryString}";
            return;
        }

        if (current.Hsts && request.IsHttps) context.Response.Headers.StrictTransportSecurity = HstsValue;

        await next(context);
    }

    /// <summary>
    /// If the connection comes from a listed proxy, take the visitor's address from X-Forwarded-For (the last address that is not itself a listed
    /// proxy, reading from the right), the scheme from X-Forwarded-Proto, and the host from X-Forwarded-Host.
    /// </summary>
    internal static void ApplyForwarded(HttpContext context, IReadOnlyList<ProxyRange> proxies)
    {
        if (proxies.Count == 0) return;
        var peer = context.Connection.RemoteIpAddress;
        if (peer is null || !proxies.Any(p => p.Contains(peer))) return;

        var headers = context.Request.Headers;
        var forwardedFor = headers["X-Forwarded-For"].ToString();
        if (forwardedFor.Length > 0)
        {
            var hops = forwardedFor.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            IPAddress? visitor = null;
            for (var i = hops.Length - 1; i >= 0; i--)
            {
                if (!IPAddress.TryParse(hops[i], out var hop)) break; // not an address: stop believing anything further left
                visitor = hop;
                if (!proxies.Any(p => p.Contains(hop))) break;
            }

            if (visitor is not null) context.Connection.RemoteIpAddress = visitor;
        }

        var scheme = headers["X-Forwarded-Proto"].ToString().Split(',')[0].Trim().ToLowerInvariant();
        if (scheme is "http" or "https") context.Request.Scheme = scheme;

        var host = headers["X-Forwarded-Host"].ToString().Split(',')[0].Trim();
        if (host.Length > 0 && PlainHost().IsMatch(host)) context.Request.Host = new HostString(host);
    }

    private static bool IsLocalVisit(HttpContext context)
    {
        var host = context.Request.Host.Host;
        var localName = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "[::1]" || host == "::1";
        return localName && context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote);
    }

    private bool IsAcmeCheck(HttpContext context) =>
        context.Request.Path.StartsWithSegments("/.well-known/acme-challenge") || acme.IsChallengePort(context.Connection);
}
