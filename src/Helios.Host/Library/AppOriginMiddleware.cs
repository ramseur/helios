// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Data;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;

namespace Helios.Host.Library;

/// <summary>
/// Serves an app's files at <c>/t/{token}/{file}</c> on the app address. There is no sign-in or cookie here: the token is the only credential, the session
/// and the person's statement are checked on every request, files come only from the app's own folder (and, for an app with its own build, only files its
/// manifest lists), and the page gets its own policy: it may contact only the websites its manifest names, and only the portal may frame it.
/// </summary>
public sealed class AppOriginMiddleware(RequestDelegate next, AppOriginOptions options)
{
    private static readonly FileExtensionContentTypeProvider Types = new() { Mappings = { [".wasm"] = "application/wasm", [".mjs"] = "text/javascript" } };

    public async Task InvokeAsync(HttpContext context)
    {
        var services = context.RequestServices;
        var ct = context.RequestAborted;
        var ports = services.GetRequiredService<AppPortSettings>();
        var ranges = await ports.GetAsync(ct);
        var requestSlot = AppAddress.SlotFor(context.Request, options, ranges); // which app port this request arrived on, if any
        var onAppHost = requestSlot is not null || AppAddress.IsConfiguredAppHost(context.Request, options);
        if (!context.Request.Path.StartsWithSegments("/t", out var rest))
        {
            if (onAppHost) { context.Response.StatusCode = StatusCodes.Status404NotFound; return; } // the app address serves apps and nothing else
            await next(context);
            return;
        }

        // "Are you there?" from the device check page: a fixed answer anyone may read, so a device can tell the apps' address is reachable and its
        // certificate trusted. It says nothing about any app.
        if (rest.Value == "/ping" && HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.Headers["Access-Control-Allow-Origin"] = "*";
            context.Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync("helios");
            return;
        }

        var (token, file) = Split(rest.Value ?? "");

        // The storage page of the Settings panel (plan W14): reached with a settings token, never an app token, and it is the only thing a settings token opens.
        if (file == StoragePath) { await ServeStorageAsync(context, services, token, requestSlot, onAppHost, ranges, ports, ct); return; }

        // What a token was just found to allow is remembered for a few seconds (see LaunchGrantCache), so the checks that read the database run once for a burst of files.
        // What depends on this request alone is checked every time: the host it came to, the cookies, the file asked for, how it was asked for.
        var grants = services.GetRequiredService<LaunchGrantCache>();
        var version = grants.Version;
        var granted = grants.TryGet(token, requestSlot, context.Request.IsHttps, out var remembered) ? remembered : null;
        var claims = granted?.Claims ?? services.GetRequiredService<LaunchTokens>().Read(token);
        // Not found, never "forbidden": a visitor learns nothing about what exists. The portal's own host never serves apps (that would put them beside its cookies).
        if (claims is null || SameHost(claims.PortalOrigin, context.Request.Host) || (!string.IsNullOrWhiteSpace(options.Host) && !onAppHost)) { await NotFound(context); return; }

        // A sign-in made on the app's own host name (someone signed in at 127.0.0.1, say) is cleared before the app's first byte arrives, so the app
        // never runs beside a sign-in of its own host. When the app shares the portal's host on a port of its own, the cookie it sees is the
        // portal's own sign-in (browsers ignore ports for cookies): that one stays, or opening an app would sign the person out. It is HttpOnly, so
        // the app can't read it, and the portal refuses requests the app starts (FetchMetadataMiddleware).
        if (!SameHostName(claims.PortalOrigin, context.Request.Host))
            foreach (var cookie in context.Request.Cookies.Keys.Where(Helios.Host.Auth.SessionCookie.IsSessionCookie).ToList())
                context.Response.Cookies.Delete(cookie, new CookieOptions { Path = "/", HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = context.Request.IsHttps });

        var grant = granted;
        if (grant is null)
        {
            var session = await services.GetRequiredService<SessionService>().FindOpenAsync(claims.SessionId, ct);
            if (session is null || !await services.GetRequiredService<StatementService>().HasActiveAsync(session.ItemId, session.UserId, ct)) { await NotFound(context); return; }

            // With app ports set, an app's files are served only on that app's own port, so one app can never run in another's origin.
            if (ranges.For(context.Request.IsHttps) is not null && (requestSlot is null || await ports.SlotOfAsync(session.ItemId, ct) != requestSlot)) { await NotFound(context); return; }

            var planned = await services.GetRequiredService<AppLauncher>().PlanAsync(session.ItemId, verifyBuild: false, ct);
            var found = planned.Plan;
            if (found is null || (found.Fingerprint ?? "-") != claims.Fingerprint) { await NotFound(context); return; }
            grant = new LaunchGrant(claims, found);
            grants.Add(token, requestSlot, context.Request.IsHttps, grant, version);
        }
        var plan = grant.Plan;

        // Where the file really is, how big and how old, and what type: found out (and checked to be inside the app's folder, not a link, not hidden and listed by the build)
        // the first time this grant sees the file, then believed for the grant's few seconds. A file that is not found is never remembered.
        if (!grant.Files.TryGetValue(file, out var served))
        {
            var found = AppLauncher.Resolve(plan, file);
            if (found is null) { await NotFound(context); return; }
            var stat = new FileInfo(found);
            Types.TryGetContentType(found, out var contentType);
            served = new ServedFile(found, stat.Length, stat.LastWriteTimeUtc.Ticks, stat.LastWriteTimeUtc, contentType, AppCompression.Compressible(found));
            if (grant.Files.Count < LaunchGrant.MaxFiles) grant.Files[file] = served;
        }

        // The app is meant to be loaded inside the portal's frame. A browser that opens an app file as a page of its own (a pasted or leaked address) is refused,
        // except the notices file, which the Launch page links to. Browsers add Sec-Fetch-Dest themselves; without it (a script) nothing is known and the token is the only check.
        if (string.Equals(context.Request.Headers["Sec-Fetch-Dest"].ToString(), "document", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(file.Trim('/'), plan.Info?.Notices?.Trim('/'), StringComparison.OrdinalIgnoreCase)) { await NotFound(context); return; }

        SetHeaders(context.Response.Headers, plan, claims.PortalOrigin);
        try { await ServeFileAsync(context, services, plan, file, served, ct); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException && !context.Response.HasStarted)
        {
            // The file (or its compressed copy) went away while this grant was remembered: forget what was found and answer as if it had never been there.
            grant.Files.TryRemove(file, out _);
            foreach (var header in (string[])["Content-Encoding", "Content-Length", "ETag", "Last-Modified", "Accept-Ranges", "Content-Type"]) context.Response.Headers.Remove(header);
            await NotFound(context);
        }
    }

    private static async Task ServeFileAsync(HttpContext context, IServiceProvider services, LaunchPlan plan, string file, ServedFile served, CancellationToken ct)
    {
        var (path, type) = (served.Path, served.ContentType);
        // A big file read in fixed-size blocks (helios-cache.js): one block as a whole answer of its own, compressed when the browser can read it.
        if (context.Request.Query.ContainsKey("helios-block")) { await ServeBlockAsync(context, services.GetRequiredService<AppCompression>(), plan, path, served.Length, served.Ticks, type, ct); return; }
        // The entry page carries a small script that counts the frames the app draws (see FrameProbe); every other file is sent exactly as it is.
        if (string.Equals(file.Trim('/'), plan.Entry.Trim('/'), StringComparison.OrdinalIgnoreCase) && served.Length <= FrameProbe.MaxPageBytes
            && string.Equals(type, "text/html", StringComparison.OrdinalIgnoreCase) && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
        {
            // The helper asks for boot.json beside the page; the build says whether there is one, so an app without one is not asked a question that gets a 404 every launch.
            var bootList = (Path.GetDirectoryName(plan.Entry.Replace('\\', '/')) ?? "").Replace('\\', '/').Trim('/');
            var noBootList = AppLauncher.Resolve(plan, bootList.Length == 0 ? "boot.json" : bootList + "/boot.json") is null;
            var page = FrameProbe.Inject(await File.ReadAllBytesAsync(path, ct), plan.Fingerprint is null ? null : $"{plan.Item.Id}-{plan.Fingerprint}", keepOff: !services.GetRequiredService<DownloadSettingsStore>().Current.KeepInBrowsers, noBootList: noBootList, arguments: plan.Arguments);
            if (page is not null)
            {
                context.Response.ContentType = "text/html";
                context.Response.ContentLength = page.Length;
                if (HttpMethods.IsGet(context.Request.Method)) await context.Response.Body.WriteAsync(page, ct);
                return;
            }
        }

        var stamp = served.Stamp;
        // A whole-file download of a kind that compresses well (WebAssembly, scripts, pages) goes out compressed once a checked copy exists (see AppCompression).
        // A request for a range is always answered from the file itself: ranges and Content-Encoding do not mix. Every answer for such a file says it varies by
        // Accept-Encoding, so a cache never hands the compressed copy to a browser that cannot read it.
        if (served.Compressible && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
        {
            context.Response.Headers.Append("Vary", "Accept-Encoding");
            var coding = context.Request.Headers.ContainsKey("Range") ? null : AppCompression.Choose(context.Request.Headers.AcceptEncoding.ToString());
            if (coding is not null && services.GetRequiredService<AppCompression>().TryGetReady(plan.Folder, plan.Fingerprint, path, served.Length, served.Ticks, coding) is { } packed)
            {
                context.Response.Headers.ContentEncoding = coding;
                await SendWholeAsync(context, packed, new FileInfo(packed).Length, type, served.LastModified, $"\"{stamp}-{coding}\"", ranges: false, ct);
                return;
            }
        }

        await SendWholeAsync(context, path, served.Length, type, served.LastModified, $"\"{stamp}\"", ranges: true, ct);
    }

    /// <summary>
    /// Sends a whole file (plan W15, the step after step 5). The ordinary request (GET or HEAD with no <c>Range</c>, <c>If-Range</c>, <c>If-Match</c> or <c>If-Unmodified-Since</c>) is answered here
    /// directly: the headers are set from what the grant already knows about the file (its size and time were read once, not for every request) and the bytes go out with
    /// <c>SendFileAsync</c>, which is what <c>Results.File</c> does after a file check and an executor of its own. <c>If-None-Match</c> and <c>If-Modified-Since</c> are answered here as the
    /// framework answers them (a 304 when the validator matches, <c>If-Modified-Since</c> only without <c>If-None-Match</c>, to the second). Anything else, ranges above all, goes to
    /// <c>Results.File</c> exactly as before, so the framework's range, precondition and multi-range rules stay the ones in use; a test sets the two against each other.
    /// </summary>
    private static async Task SendWholeAsync(HttpContext context, string path, long length, string? type, DateTimeOffset lastModified, string etag, bool ranges, CancellationToken ct)
    {
        var request = context.Request;
        var response = context.Response;
        var asked = request.Headers;
        var plain = (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            && !asked.ContainsKey(Microsoft.Net.Http.Headers.HeaderNames.Range) && !asked.ContainsKey(Microsoft.Net.Http.Headers.HeaderNames.IfRange)
            && !asked.ContainsKey(Microsoft.Net.Http.Headers.HeaderNames.IfMatch) && !asked.ContainsKey(Microsoft.Net.Http.Headers.HeaderNames.IfUnmodifiedSince);
        var tag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue(etag);
        if (!plain)
        {
            await Results.File(path, type ?? "application/octet-stream", lastModified: lastModified, entityTag: tag, enableRangeProcessing: ranges).ExecuteAsync(context);
            return;
        }

        var modified = new DateTimeOffset(lastModified.Year, lastModified.Month, lastModified.Day, lastModified.Hour, lastModified.Minute, lastModified.Second, lastModified.Offset);   // to the second, as in the header
        var typed = request.GetTypedHeaders();
        // As the framework decides it: each validator that was sent says "not modified" or "send it", and a 304 needs at least one that was sent and none that says "send it".
        bool? byTag = typed.IfNoneMatch is { Count: > 0 } none ? !none.Any(t => t.Equals(Microsoft.Net.Http.Headers.EntityTagHeaderValue.Any) || t.Compare(tag, useStrongComparison: false)) : null;
        bool? byDate = typed.IfModifiedSince is { } since && since <= DateTimeOffset.UtcNow ? modified > since : null;
        var notModified = (byTag is not null || byDate is not null) && byTag != true && byDate != true;

        var sent = response.GetTypedHeaders();
        sent.LastModified = modified;
        sent.ETag = tag;
        if (notModified) { response.StatusCode = StatusCodes.Status304NotModified; return; }   // a 304 carries the validators and nothing about the body, as the framework's does
        response.ContentType = type ?? "application/octet-stream";
        if (ranges) response.Headers.AcceptRanges = "bytes";
        response.ContentLength = length;
        if (HttpMethods.IsHead(request.Method)) return;
        await response.SendFileAsync(path, 0, null, ct);   // to the end of the file: with a count the test server's copy allocated about 16 KB more a request (measured)
    }

    /// <summary>
    /// <c>file?helios-block=N&amp;helios-size=S[&amp;helios-etag=...]</c>: bytes [N*S, N*S+S) of the file (the last block may be short) as a whole 200 answer, not a range, so
    /// <c>Content-Encoding</c> can be used: compressed (Brotli, else gzip) when the browser says it can read it and the block shrinks, otherwise exactly as it is. The
    /// browser unpacks it, so the app gets the same bytes either way. An optional ETag (the file's, from an earlier answer) must still be the file's or the answer is 412.
    /// </summary>
    private static async Task ServeBlockAsync(HttpContext context, AppCompression compression, LaunchPlan plan, string path, long length, long ticks, string? type, CancellationToken ct)
    {
        var response = context.Response;
        if (!HttpMethods.IsGet(context.Request.Method)) { response.StatusCode = StatusCodes.Status405MethodNotAllowed; return; }
        var query = context.Request.Query;
        if (context.Request.Headers.ContainsKey("Range") || !int.TryParse(query["helios-block"], out var index) || index < 0
            || !int.TryParse(query["helios-size"], out var blockSize) || blockSize < AppCompression.MinBlockBytes || blockSize > AppCompression.MaxBlockBytes)
        { response.StatusCode = StatusCodes.Status400BadRequest; return; }

        var offset = (long)index * blockSize;
        if (offset >= length) { response.StatusCode = StatusCodes.Status416RangeNotSatisfiable; return; }
        if (query.TryGetValue("helios-etag", out var wanted) && wanted.ToString() != $"\"{length:x}-{ticks:x}\"") { response.StatusCode = StatusCodes.Status412PreconditionFailed; return; }

        var count = (int)Math.Min(blockSize, length - offset);
        response.Headers.Append("Vary", "Accept-Encoding");
        response.ContentType = type ?? "application/octet-stream";
        var coding = count >= AppCompression.MinBytes ? AppCompression.Choose(context.Request.Headers.AcceptEncoding.ToString()) : null;
        var packed = coding is null ? null : await compression.TryGetBlockAsync(plan.Folder, plan.Fingerprint, path, length, ticks, index, blockSize, coding, ct);
        if (packed is not null)
        {
            response.Headers.ContentEncoding = coding;
            response.ContentLength = new FileInfo(packed).Length;
            await response.SendFileAsync(packed, 0, null, ct);
            return;
        }
        response.ContentLength = count;
        await response.SendFileAsync(path, offset, count, ct);
    }

    public const string StoragePath = "helios-storage";

    /// <summary>
    /// <c>/t/{settings token}/helios-storage</c>: one tiny page with none of the app's code, only the storage half of the frame script, so the Settings panel can show and clear what this
    /// address keeps without starting the app. Everything is checked as for an app file (the person's statement, the app's own port, never the portal's host, only the portal may
    /// frame it, never a page of its own) except that no session is needed. Anything wrong is a plain 404.
    /// </summary>
    private async Task ServeStorageAsync(HttpContext context, IServiceProvider services, string token, int? requestSlot, bool onAppHost, AppPortRanges ranges, AppPortSettings ports, CancellationToken ct)
    {
        var claims = services.GetRequiredService<LaunchTokens>().ReadSettings(token);
        if (claims is null || !(HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            || SameHost(claims.PortalOrigin, context.Request.Host) || (!string.IsNullOrWhiteSpace(options.Host) && !onAppHost)) { await NotFound(context); return; }
        if (string.Equals(context.Request.Headers["Sec-Fetch-Dest"].ToString(), "document", StringComparison.OrdinalIgnoreCase)) { await NotFound(context); return; }

        var item = await services.GetRequiredService<LibraryService>().FindItemAsync(claims.ItemId, ct);
        if (item is not { Status.Playable: true } || !await services.GetRequiredService<StatementService>().HasActiveAsync(claims.ItemId, claims.UserId, ct)) { await NotFound(context); return; }
        if (ranges.For(context.Request.IsHttps) is not null && (requestSlot is null || await ports.SlotOfAsync(claims.ItemId, ct) != requestSlot)) { await NotFound(context); return; }

        var headers = context.Response.Headers;
        headers["Content-Security-Policy"] = $"default-src 'none'; script-src 'unsafe-inline'; frame-ancestors {claims.PortalOrigin}";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Embedder-Policy"] = "require-corp";
        headers["Cross-Origin-Resource-Policy"] = "cross-origin";
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cache-Control"] = "no-store";
        var page = FrameProbe.StoragePage();
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength = page.Length;
        if (HttpMethods.IsGet(context.Request.Method)) await context.Response.Body.WriteAsync(page, ct);
    }

    private static Task NotFound(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }

    private static bool SameHost(string origin, HostString host) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && string.Equals(uri.Authority, host.Value, StringComparison.OrdinalIgnoreCase);

    /// <summary>The same host name or address, whatever the port.</summary>
    private static bool SameHostName(string origin, HostString host) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && string.Equals(uri.Host, host.Host, StringComparison.OrdinalIgnoreCase);

    private static (string Token, string File) Split(string rest)
    {
        var trimmed = rest.TrimStart('/');
        var slash = trimmed.IndexOf('/');
        // The server has already decoded the path once. Decoding it again would turn a file name that really contains "%20" into a different file, and is how
        // "%252e%252e" could become ".." later, so it is used as it is; Resolve checks this final text.
        return slash < 0 ? (trimmed, "") : (trimmed[..slash], trimmed[(slash + 1)..]);
    }

    /// <summary>
    /// The app's own policy, built from what an admin allowed it (<see cref="OutsideChoices"/>) and nothing wider. With nothing allowed, scripts may be inline and may
    /// compile WebAssembly (the app's code is the app's own business on its own origin), it can connect only to the hosts its manifest names, and it can't be framed by
    /// anything but the portal. Each option that is On opens exactly its own kind of access: scripts, styles, fonts, pictures, sound and video, workers, frames, connections,
    /// WebSockets, forms, running text as code, and files that carry no resource policy (the browser's credentialless mode).
    /// </summary>
    public static void SetHeaders(IHeaderDictionary headers, LaunchPlan plan, string portalOrigin)
    {
        var allowed = OutsideChoices.Parse(plan.Item.OutsideAccess);
        headers["Content-Security-Policy"] = AppPolicy.ContentSecurityPolicy(allowed, plan.Network, portalOrigin);
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Embedder-Policy"] = allowed.IsOn(OutsideOptions.Corp) ? "credentialless" : "require-corp";
        headers["Cross-Origin-Resource-Policy"] = "cross-origin"; // the portal's page frames it
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=(), fullscreen=(self), gamepad=(self)";
        headers["Cache-Control"] = "private, no-cache";
    }
}
