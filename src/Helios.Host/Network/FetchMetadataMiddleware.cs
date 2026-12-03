// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Host.Network;

/// <summary>
/// A resource-isolation policy built on the browser's Fetch Metadata headers (<c>Sec-Fetch-Site</c>, <c>-Mode</c>, <c>-Dest</c>), the current recommended defence
/// against cross-site request forgery and cross-site leaks, on top of the <c>SameSite=Strict</c> cookie and the anti-forgery tokens. Browsers add these headers
/// themselves and a web page cannot change them. For the portal:
/// a request from this site's own pages (<c>same-origin</c>) or typed or bookmarked by the person (<c>none</c>) is allowed; a link followed from another site
/// is allowed only as a plain page visit (a GET navigation to a document), where the strict cookie is not sent anyway; everything else from another site, or
/// from another origin on the same site such as an app on another port, is refused. A request without the headers (an older browser, a script, <c>curl</c>, a
/// health check) is let through, because nothing is known about it; the other defences still apply to it. Browsers only send the headers to secure or
/// local addresses, so on a plain-HTTP network address this check does nothing and those other defences carry it.
/// </summary>
public sealed class FetchMetadataMiddleware(RequestDelegate next)
{
    public static bool Allowed(string? site, string? mode, string? dest, string method)
    {
        if (string.IsNullOrEmpty(site)) return true;
        if (site is "same-origin" or "none") return true;
        return (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) && mode == "navigate" && dest == "document";
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var h = context.Request.Headers;
        if (Allowed(h["Sec-Fetch-Site"].ToString(), h["Sec-Fetch-Mode"].ToString(), h["Sec-Fetch-Dest"].ToString(), context.Request.Method)) { await next(context); return; }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "text/plain";
        await context.Response.WriteAsync("Helios does not answer requests started by another site.");
    }
}
