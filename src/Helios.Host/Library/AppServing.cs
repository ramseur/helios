// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Data;
using Helios.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Helios.Host.Library;

/// <summary>The settings for the app address. <c>Helios:AppHost</c>, such as <c>apps.home.example</c> or <c>127.0.0.1:5171</c>, overrides the automatic choice.</summary>
public sealed record AppOriginOptions(string? Host);

/// <summary>
/// Where an app is served from, best first:
/// <list type="number">
/// <item>the host an admin set in <c>Helios:AppHost</c>;</item>
/// <item>on this PC, the other of <c>localhost</c> and <c>127.0.0.1</c> (different hosts that reach the same listener);</item>
/// <item>over HTTPS, another address on the installed certificate, such as this computer's public IPv6 address when people sign in at the public IPv4
/// one (<paramref name="otherHost"/> of <see cref="For"/>, found by <see cref="OtherAddress"/>);</item>
/// <item>the portal's own host on the app's own port. Browsers share cookies across ports, so this relies on the sign-in cookies being HttpOnly (an
/// app can read none of them), on the browser binding (<see cref="Helios.Host.Auth.BrowserBinding"/>: an app cannot plant a sign-in of its own) and on
/// the portal refusing requests an app starts (<see cref="Helios.Host.Network.FetchMetadataMiddleware"/>).</item>
/// </list>
/// </summary>
public static class AppAddress
{
    /// <summary>
    /// The origin (scheme, host and port) apps are served from for a person using the portal at this request, or null if there isn't one.
    /// With an app port range saved (<paramref name="range"/> and <paramref name="slot"/>), each app has its own port, so its own origin. Without one, every app
    /// uses the portal's own port on the other host name, and apps share one origin (only possible with a separate host name).
    /// </summary>
    public static string? For(HttpRequest request, AppOriginOptions options, PortRange? range = null, int? slot = null, string? otherHost = null)
    {
        var host = request.Host;
        var appPort = range is not null && slot is int s ? $":{range.PortFor(s)}" : null;

        if (!string.IsNullOrWhiteSpace(options.Host))
        {
            var configured = options.Host.Trim();
            if (appPort is null) return string.Equals(configured, host.Value, StringComparison.OrdinalIgnoreCase) ? null : $"{request.Scheme}://{configured}";
            var name = HostName(configured);
            return string.Equals(name, host.Host, StringComparison.OrdinalIgnoreCase) ? null : $"{request.Scheme}://{name}{appPort}";
        }

        var port = appPort ?? (host.Port is int p ? $":{p}" : "");
        if (host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return $"{request.Scheme}://127.0.0.1{port}";
        if (host.Host == "127.0.0.1") return $"{request.Scheme}://localhost{port}";
        if (!string.IsNullOrEmpty(otherHost)) return $"{request.Scheme}://{otherHost}{port}";
        if (appPort is not null) return $"{request.Scheme}://{host.Host}{appPort}"; // the same host, the app's own port
        return null;
    }

    /// <summary>
    /// Another address on the installed certificate that apps can use as a host of their own, for an HTTPS visit to one of its addresses: the other
    /// address family first (a visit to the public IPv4 address gets the public IPv6 one), and only an address as public as the one visited.
    /// Null for a plain-HTTP visit, a visit by name, or a visit on this PC (which swaps localhost and 127.0.0.1 instead). IPv6 comes in brackets.
    /// </summary>
    public static string? OtherAddress(HttpRequest request, IEnumerable<string> certificateNames)
    {
        if (!request.IsHttps || Helios.Host.Network.HostCheckMiddleware.IsThisPc(request.Host.Host)) return null;
        if (!System.Net.IPAddress.TryParse(request.Host.Host.Trim('[', ']'), out var visited)) return null;
        var isPublic = Helios.Host.Acme.AcmeRules.IsPublic(visited);
        var other = certificateNames
            .Select(n => System.Net.IPAddress.TryParse(n, out var ip) ? ip : null).OfType<System.Net.IPAddress>()
            .Where(ip => !ip.Equals(visited) && !System.Net.IPAddress.IsLoopback(ip) && Helios.Host.Acme.AcmeRules.IsPublic(ip) == isPublic)
            .OrderBy(ip => ip.AddressFamily == visited.AddressFamily ? 1 : 0)
            .FirstOrDefault();
        return other is null ? null : other.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{other}]" : other.ToString();
    }

    /// <summary>The host name in "name" or "name:port" (an IPv6 address in brackets keeps them).</summary>
    private static string HostName(string hostAndPort)
    {
        if (hostAndPort.StartsWith('[')) { var end = hostAndPort.IndexOf(']'); return end > 0 ? hostAndPort[..(end + 1)] : hostAndPort; }
        var colon = hostAndPort.LastIndexOf(':');
        return colon > 0 && hostAndPort.IndexOf(':') == colon ? hostAndPort[..colon] : hostAndPort;
    }

    /// <summary>Which app port this request arrived on (its slot), or null if it did not arrive on one of the saved app ports for its scheme.</summary>
    public static int? SlotFor(HttpRequest request, AppOriginOptions options, AppPortRanges ranges) =>
        ranges.For(request.IsHttps) is { } range && request.Host.Port is int port && range.Contains(port)
        && (string.IsNullOrWhiteSpace(options.Host) || string.Equals(HostName(options.Host.Trim()), request.Host.Host, StringComparison.OrdinalIgnoreCase))
            ? port - range.Start : null;

    public static bool IsConfiguredAppHost(HttpRequest request, AppOriginOptions options) =>
        !string.IsNullOrWhiteSpace(options.Host) && string.Equals(options.Host.Trim(), request.Host.Value, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What a launch token says: which session, which approved build, and which portal may frame the app.</summary>
public sealed record LaunchClaims(int SessionId, string Fingerprint, string PortalOrigin);

/// <summary>What a settings token says: which person, which app, and which portal may frame the storage page. No session and no build.</summary>
public sealed record SettingsClaims(int UserId, int ItemId, string PortalOrigin);

/// <summary>
/// Short-lived signed tokens for the app address. The app origin has no sign-in and no cookies, so the token in the address is its only credential;
/// it names the session and build, expires, and is useless once the session ends (the session is checked on every request).
/// </summary>
public sealed partial class LaunchTokens(IDataProtectionProvider protection)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(4);
    private readonly ITimeLimitedDataProtector _protector = protection.CreateProtector("Helios.AppLaunch").ToTimeLimitedDataProtector();

    /// <summary>
    /// A settings token is another kind of token: it names a person and an app (not a session), lives minutes, is made with a purpose of its own so a launch token is never
    /// accepted as one and the other way round, and the app address serves exactly one page for it, the storage page (<c>helios-storage</c>), never an app file.
    /// </summary>
    public static readonly TimeSpan SettingsLifetime = TimeSpan.FromMinutes(10);
    private readonly ITimeLimitedDataProtector _settings = protection.CreateProtector("Helios.AppSettings").ToTimeLimitedDataProtector();

    public string IssueSettings(int userId, int itemId, string portalOrigin) =>
        _settings.Protect($"{userId}|{itemId}|{portalOrigin}", SettingsLifetime);

    public SettingsClaims? ReadSettings(string token)
    {
        try
        {
            var parts = _settings.Unprotect(token).Split('|', 3);
            return parts.Length == 3 && int.TryParse(parts[0], out var user) && int.TryParse(parts[1], out var item) && IsPlainOrigin(parts[2]) ? new SettingsClaims(user, item, parts[2]) : null;
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException)
        {
            return null; // tampered, expired, a launch token, or made by another host
        }
    }

    public string Issue(int sessionId, string? fingerprint, string portalOrigin) =>
        _protector.Protect($"{sessionId}|{fingerprint ?? "-"}|{portalOrigin}", Lifetime);

    /// <summary>
    /// True for a plain <c>scheme://host[:port]</c> and nothing else. The portal's address is written into a header on every app file, so it must never carry
    /// spaces, semicolons or other text that could add to the policy; it comes from the visitor's Host header, which Helios does not control.
    /// </summary>
    public static bool IsPlainOrigin(string? origin) =>
        origin is { Length: > 0 and <= 300 } && PlainOrigin().IsMatch(origin) && Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == origin;

    [System.Text.RegularExpressions.GeneratedRegex(@"^https?://[A-Za-z0-9.\-\[\]:]+$")]
    private static partial System.Text.RegularExpressions.Regex PlainOrigin();

    public LaunchClaims? Read(string token)
    {
        try
        {
            var parts = _protector.Unprotect(token).Split('|', 3);
            return parts.Length == 3 && int.TryParse(parts[0], out var id) && IsPlainOrigin(parts[2]) ? new LaunchClaims(id, parts[1], parts[2]) : null;
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException)
        {
            return null; // tampered, expired, or made by another host
        }
    }
}

public sealed record SessionRow(int Id, int ItemId, string AppName, string Category, DateTimeOffset StartedAt);

/// <summary>A person's sessions. MVP: one open session at a time; opening another app ends the first.</summary>
public sealed class SessionService(HeliosDbContext db, TimeProvider clock)
{
    public const string EndedByPerson = "Ended by the person";
    public const string Replaced = "Replaced by another app";
    public const string NoLongerOpenable = "The app can no longer be opened";

    /// <summary>Finished sessions only feed "Continue playing", so ones older than this are removed (the audit log keeps its own record).</summary>
    public static readonly TimeSpan KeepEnded = TimeSpan.FromDays(180);
    private static long _nextPruneTicks;

    /// <summary>
    /// Removes finished sessions older than <see cref="KeepEnded"/>. Without it the table only grows. Runs at most about twice a day (and only when a session
    /// is opened, so a quiet host does nothing); <paramref name="force"/> skips that wait.
    /// </summary>
    public async Task<int> PruneAsync(CancellationToken ct, bool force = false)
    {
        var now = clock.GetUtcNow();
        if (!force && now.UtcTicks < Interlocked.Read(ref _nextPruneTicks)) return 0;
        Interlocked.Exchange(ref _nextPruneTicks, (now + TimeSpan.FromHours(12)).UtcTicks);

        // SQLite can't compare these dates in a query, and a person has few finished sessions a day, so the cut-off is applied after loading just the ids and dates.
        var cutoff = now - KeepEnded;
        var old = (await db.AppSessions.AsNoTracking().Where(s => s.EndedAt != null).Select(s => new { s.Id, s.EndedAt }).ToListAsync(ct))
            .Where(s => s.EndedAt < cutoff).Select(s => s.Id).ToList();
        var removed = 0;
        foreach (var batch in old.Chunk(500)) removed += await db.AppSessions.Where(s => batch.Contains(s.Id)).ExecuteDeleteAsync(ct);
        return removed;
    }

    /// <summary>Opens a session for this app, reusing the person's open one for the same app, and ends any other open session. Returns both.</summary>
    public async Task<(AppSession Session, IReadOnlyList<SessionRow> Replaced)> OpenAsync(int userId, int itemId, string? fingerprint, CancellationToken ct)
    {
        await PruneAsync(ct);
        var open = await db.AppSessions.Where(s => s.UserId == userId && s.EndedAt == null).ToListAsync(ct);
        var replaced = new List<SessionRow>();
        foreach (var other in open.Where(s => s.ItemId != itemId))
        {
            replaced.Add(await RowAsync(other, ct));
            other.EndedAt = clock.GetUtcNow();
            other.EndReason = Replaced;
        }

        // The other app's session is ended first and on its own: the database allows one open session per person, and a new row must not arrive before the old one has closed.
        if (replaced.Count > 0) await db.SaveChangesAsync(ct);

        var session = open.FirstOrDefault(s => s.ItemId == itemId);
        if (session is null)
        {
            session = new AppSession { UserId = userId, ItemId = itemId, BuildFingerprint = fingerprint, StartedAt = clock.GetUtcNow() };
            db.AppSessions.Add(session);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                // A second open (a double click, a second tab) got there first: use the session it made.
                db.ChangeTracker.Clear();
                session = await db.AppSessions.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId && s.ItemId == itemId && s.EndedAt == null, ct) ?? throw new InvalidOperationException("The session could not be opened.");
            }
        }
        else await db.SaveChangesAsync(ct);
        return (session, replaced);
    }

    public async Task<SessionRow?> CurrentAsync(int userId, CancellationToken ct)
    {
        var s = await db.AppSessions.AsNoTracking().Where(x => x.UserId == userId && x.EndedAt == null).ToListAsync(ct);
        var latest = s.OrderByDescending(x => x.StartedAt).FirstOrDefault();
        return latest is null ? null : await RowAsync(latest, ct);
    }

    /// <summary>An open session (any person's), for the app address to check before serving a file.</summary>
    public Task<AppSession?> FindOpenAsync(int sessionId, CancellationToken ct) =>
        db.AppSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId && s.EndedAt == null, ct);

    public async Task<SessionRow?> EndAsync(int sessionId, int userId, CancellationToken ct, string reason = EndedByPerson)
    {
        var session = await db.AppSessions.FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId && s.EndedAt == null, ct);
        if (session is null) return null;
        var row = await RowAsync(session, ct);
        session.EndedAt = clock.GetUtcNow();
        session.EndReason = reason;
        await db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>The apps this person opened most recently, newest first, once each.</summary>
    public async Task<IReadOnlyList<int>> RecentItemIdsAsync(int userId, int take, CancellationToken ct) =>
        // Newest first by id (ids only go up), grouped and limited in the database, so the whole history is not loaded.
        await db.AppSessions.AsNoTracking().Where(s => s.UserId == userId).GroupBy(s => s.ItemId)
            .Select(g => new { Id = g.Key, Last = g.Max(x => x.Id) }).OrderByDescending(x => x.Last).Take(take).Select(x => x.Id).ToListAsync(ct);

    /// <summary>The apps this person opened most recently, newest first, once each, with when each was last opened (for "Played yesterday" on the Library).</summary>
    public async Task<IReadOnlyList<(int ItemId, DateTimeOffset LastOpened)>> RecentOpensAsync(int userId, int take, CancellationToken ct)
    {
        var last = await db.AppSessions.AsNoTracking().Where(s => s.UserId == userId).GroupBy(s => s.ItemId)
            .Select(g => new { Id = g.Key, Last = g.Max(x => x.Id) }).OrderByDescending(x => x.Last).Take(take).ToListAsync(ct);
        var ids = last.Select(x => x.Last).ToList();
        var started = await db.AppSessions.AsNoTracking().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.StartedAt, ct);
        return last.Select(x => (x.Id, started[x.Last])).ToList();
    }

    private async Task<SessionRow> RowAsync(AppSession s, CancellationToken ct)
    {
        var item = await db.LibraryItems.AsNoTracking().Where(i => i.Id == s.ItemId).Select(i => new { i.Name, i.Category }).FirstAsync(ct);
        return new SessionRow(s.Id, s.ItemId, item.Name, item.Category, s.StartedAt);
    }
}

/// <summary>What the app address needs to serve one app: its folder, its first page, the websites it may contact, and which files may be served.</summary>
public sealed record LaunchPlan(LibraryItem Item, string Folder, string Entry, IReadOnlyList<string> Network, IReadOnlyDictionary<string, long>? Listed, string? Fingerprint,
    AppInfo? Info = null, IReadOnlyList<BundleBuild>? Builds = null, IReadOnlyList<string>? Arguments = null,
    string? DataFolder = null, IReadOnlyDictionary<string, long>? DataListing = null);

/// <summary>What an app's build says about itself, shown to everyone who opens it (the license notice standard): who made it, its license, and where its source and notices are.</summary>
public sealed record AppInfo(string Name, string Version, string? Publisher, string License, string? TermsUrl, string? SourceUrl, string? Notices);

public sealed record LaunchPlanResult(LaunchPlan? Plan, string? Error);

/// <summary>Works out whether an app can be opened now and how its files are served: only files its build lists, or, for a provider, plain files in its folder.</summary>
public sealed class AppLauncher(LibraryService library, ProviderSettingsService providerSettings, BuildCache builds)
{
    /// <param name="verifyBuild">True when opening: every file of an app's own build is hashed against its manifest and the approved fingerprint. False per file request.</param>
    public async Task<LaunchPlanResult> PlanAsync(int itemId, bool verifyBuild, CancellationToken ct)
    {
        var row = await library.FindItemAsync(itemId, ct);
        if (row is null) return new(null, "That app isn't in the library.");
        if (!row.Status.Playable) return new(null, row.Status.Reason);
        var item = row.Item;

        if (item.RunsWith == RunsWith.AppFolder)
        {
            if (verifyBuild)
            {
                // Reading every byte of a big app takes minutes. If nothing in the folder has been written since this build last passed in full, that is not repeated.
                // The signature is taken before the check, so a file changed while it runs is caught the next time.
                var signature = BundleSignature.Compute(item.AppFolder);
                if (!builds.IsVerified(item.AppFolder, item.BuildFingerprint, signature))
                {
                    var gate = BundleGate.Check(item.AppFolder, item.BuildFingerprint);
                    if (gate.Outcome != GateOutcome.Ok)
                    {
                        builds.Forget(item.AppFolder);
                        return new(null, "The build isn't the approved one any more. An admin needs to check it and approve it again.");
                    }
                    if (signature is not null && item.BuildFingerprint is not null) builds.MarkVerified(item.AppFolder, item.BuildFingerprint, signature);
                }

                // The data folder, if the app has one, is held to the same rule: read in full unless nothing in it has been written since it last passed.
                if (item.DataFolder is not null && library.CheckData(item) is not null)
                    return new(null, "The app's data folder isn't the approved one any more. An admin needs to check it and approve it again.");
            }

            // Per file request only the manifest is needed (opening already verified the files), and it is kept parsed until the file changes.
            var parsed = builds.Manifest(item.AppFolder);
            if (parsed is null) return new(null, "The build isn't valid. An admin needs to check it.");
            var manifest = parsed.Manifest;
            // The files the data folder had when it last passed the check; without that list nothing under /data/ is served.
            var dataListing = item.DataFolder is null ? null : builds.DataListing(item.DataFolder, item.DataFingerprint);
            return new(new LaunchPlan(item, item.AppFolder, manifest.Entry, manifest.Network, parsed.Listed, item.BuildFingerprint,
                new AppInfo(manifest.Name, manifest.Version, manifest.Publisher, manifest.License.Id, manifest.License.TermsUrl, manifest.License.SourceUrl, manifest.Notices), manifest.Builds, manifest.Arguments,
                item.DataFolder, dataListing), null);
        }

        if (!await providerSettings.IsOfferedAsync(item.RunsWith ?? "", ct) && BuiltInProviders.Find(item.RunsWith ?? "") is not null)
            return new(null, "That provider is hidden. An admin can turn it on under Providers.");
        if (BuiltInProviders.Find(item.RunsWith ?? "") is null) return new(null, "Only WebAssembly apps can be opened in the browser so far.");
        if (!File.Exists(Path.Combine(item.AppFolder, "index.html"))) return new(null, "The app folder has no index.html, which is the page WebAssembly apps are opened from.");
        return new(new LaunchPlan(item, item.AppFolder, "index.html", [], null, null), null);
    }

    /// <summary>The real file for a path inside the app, or null. Never outside the app's folder, never a link, never a hidden file or the build's own manifest.</summary>
    public static string? Resolve(LaunchPlan plan, string relative)
    {
        if (string.IsNullOrEmpty(relative)) relative = plan.Entry;
        if (relative.Contains('\\') || relative.Contains(':') || relative.StartsWith('/') || relative.Contains('\0')) return null;
        var segments = relative.Split('/');
        if (segments.Any(s => s.Length == 0 || s == "." || s == ".." || s.StartsWith('.'))) return null;
        if (string.Equals(relative, BundleValidator.ManifestFile, StringComparison.OrdinalIgnoreCase)) return null;

        // Under /data/ the app reaches its data folder: only files that folder had when it passed the check, by the same rules as the app's own files.
        var root = plan.Folder;
        var listed = plan.Listed;
        if (plan.DataFolder is not null && segments.Length > 1 && string.Equals(segments[0], DataFolder.UrlPrefix, StringComparison.Ordinal))
        {
            if (plan.DataListing is null) return null;
            root = plan.DataFolder;
            listed = plan.DataListing;
            segments = segments[1..];
            relative = string.Join('/', segments);
        }
        if (listed is not null && !listed.ContainsKey(relative)) return null;

        var current = root;
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            FileSystemInfo part = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!part.Exists || part.LinkTarget is not null || part.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null; // missing, or a link of any kind
        }

        var full = Path.GetFullPath(current);
        if (!LibraryPaths.IsInside(Path.GetFullPath(root), full) || !File.Exists(full)) return null;
        if (listed is not null && new FileInfo(full).Length != listed[relative]) return null; // cheap check; opening hashes everything
        return full;
    }
}
