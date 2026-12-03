// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Host.Library;

namespace Helios.Host.Network;

/// <summary>
/// Stops a web page on the internet from reaching a Helios that only this PC can see ("DNS rebinding"): the page's own name is made to point at 127.0.0.1,
/// so the browser sends its requests to Helios with that name in the Host header, and Helios would answer pages that need no sign-in.
/// A visit that comes from this PC itself must use a name for this PC (localhost, 127.x, ::1) or the app host the admin set.
/// A visit from another device is not checked here (it can already reach Helios directly), and neither is one from a proxy the admin listed,
/// which passes the real site name along.
/// </summary>
public sealed class HostCheckMiddleware(RequestDelegate next, NetworkSettingsStore settings, AppOriginOptions appOrigin)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (IsAllowed(context.Request.Host.Host, context.Connection.RemoteIpAddress, settings.Proxies, appOrigin.Host)) { await next(context); return; }
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        context.Response.ContentType = "text/plain";
        await context.Response.WriteAsync("This address does not reach Helios. Use http://localhost, or the address an admin has set up.");
    }

    public static bool IsAllowed(string host, IPAddress? peer, IReadOnlyList<ProxyRange> proxies, string? appHost)
    {
        if (peer is null || !IPAddress.IsLoopback(peer)) return true;   // only visits from this PC are the rebinding case
        if (proxies.Any(p => p.Contains(peer))) return true;            // a proxy the admin listed on this PC
        return IsThisPc(host) || (!string.IsNullOrWhiteSpace(appHost) && string.Equals(host, HostString.FromUriComponent(appHost.Trim()).Host, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsThisPc(string host)
    {
        host = host.Trim('[', ']');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
    }
}
