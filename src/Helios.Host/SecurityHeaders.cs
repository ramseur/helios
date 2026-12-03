// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Host;

/// <summary>
/// Headers that tell the browser what a page may do, so that a cross-site scripting mistake somewhere can't become a break-in:
/// scripts only from this site (none inline), no framing, no guessing of file types, no referrer sent, and sensitive pages never cached.
/// </summary>
public static class SecurityHeaders
{
    /// <summary>Scripts, styles, connections, forms, and images may only come from this site: no inline script, no inline style attribute, no style block.</summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; media-src 'self'; " +
        "connect-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none'";

    private const string FrameKey = "Helios.FrameOrigin";
    private const string ConnectKey = "Helios.ConnectOrigin";
    private const string IsolateKey = "Helios.Isolate";
    private const string StorageFrameKey = "Helios.StorageFrames";

    /// <summary>The launch page alone may frame the app address: it adds that origin to its policy and turns on the isolation header the framed app needs.</summary>
    public static void AllowFraming(this HttpContext context, string appOrigin) => context.Items[FrameKey] = appOrigin;

    /// <summary>
    /// The Library may frame the storage page of the apps it lists (the Settings panel, plan W14): their origins are added to <c>frame-src</c> and nothing else changes
    /// (no isolation header). They come from Helios's own settings and are checked to be plain origins.
    /// </summary>
    public static void AllowStorageFrames(this HttpContext context, IEnumerable<string> appOrigins)
    {
        var list = appOrigins.Where(Helios.Host.Library.LaunchTokens.IsPlainOrigin).Distinct().ToList();
        if (list.Count > 0) context.Items[StorageFrameKey] = string.Join(' ', list);
    }

    /// <summary>The device check page alone may ask the apps' address whether it answers: it adds those origins to <c>connect-src</c>. They come from Helios's own settings, never from the request alone.</summary>
    public static void AllowConnect(this HttpContext context, string origins)
    {
        if (origins.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } list && list.All(Helios.Host.Library.LaunchTokens.IsPlainOrigin))
            context.Items[ConnectKey] = string.Join(' ', list);
    }

    /// <summary>Turns on cross-origin isolation for this page, so it measures threads as an app's page would get them.</summary>
    public static void Isolate(this HttpContext context) => context.Items[IsolateKey] = true;

    public static IApplicationBuilder UseHeliosSecurityHeaders(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            context.Response.OnStarting(() =>
            {
                var policy = ContentSecurityPolicy;
                if (context.Items[FrameKey] is string appOrigin)
                {
                    policy = policy.Replace("default-src 'none';", $"default-src 'none'; frame-src {appOrigin};");
                    headers["Cross-Origin-Embedder-Policy"] = "require-corp"; // lets the framed app be cross-origin isolated (threads)
                }
                if (context.Items[StorageFrameKey] is string storage) policy = policy.Replace("default-src 'none';", $"default-src 'none'; frame-src {storage};");
                if (context.Items[ConnectKey] is string connect) policy = policy.Replace("connect-src 'self';", $"connect-src 'self' {connect};");
                if (context.Items[IsolateKey] is true) headers["Cross-Origin-Embedder-Policy"] = "require-corp";
                headers["Content-Security-Policy"] = policy;
                headers["X-Content-Type-Options"] = "nosniff";
                headers["X-Frame-Options"] = "DENY";
                headers["Referrer-Policy"] = "no-referrer";
                headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
                headers["Cross-Origin-Opener-Policy"] = "same-origin";

                // Pages and API answers are private to the signed-in person; don't leave them in a shared browser's cache. Static files keep their own caching.
                var type = context.Response.ContentType ?? "";
                if (!headers.ContainsKey("Cache-Control") && (type.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) || type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)))
                    headers["Cache-Control"] = "no-store";
                return Task.CompletedTask;
            });
            await next();
        });
}
