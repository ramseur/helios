// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Auth;
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages;

/// <summary>
/// One open session: the app in a sandboxed frame served from its own address. Opening checks the build against what an admin approved, then hands
/// the page a short-lived token; this page is the only one allowed to frame the app address.
/// </summary>
public sealed class LaunchModel(LibraryService library, StatementService statements, SessionService sessions, AppLauncher launcher,
    LaunchTokens tokens, AppOriginOptions origin, AppPortSettings ports, IPortProbe probe, CertificateStore certificates) : PageModel
{
    /// <summary>The person's own open session. The address carries no session number: this page always shows the signed-in person's current session, so there is nothing to change in the address to reach another.</summary>
    public int Session { get; private set; }

    /// <summary>Open even though the app's port looked closed from this computer (a proxy or firewall setup this check can't see).</summary>
    [BindProperty(SupportsGet = true)] public bool Anyway { get; set; }
    public bool CanTryAnyway { get; private set; }

    public ItemRow? App { get; private set; }
    public string? FrameUrl { get; private set; }
    public string? Error { get; private set; }
    public bool Insecure { get; private set; }

    /// <summary>The app address, so the page can check that messages really come from the app's frame.</summary>
    public string AppOrigin { get; private set; } = "";

    /// <summary>True when an admin has turned the app ports off, so every app shares one address (and so one browser storage). Erasing everything then also erases the other apps' data, and the page says so.</summary>
    public bool SharedAddress { get; private set; }

    /// <summary>
    /// When the app is given an address of its own (this computer's IPv6 address, say), the same app on the portal's host and its own port. The page
    /// switches to it by itself if the device can't reach the first (a phone with IPv4 only, a router that blocks incoming IPv6).
    /// </summary>
    public string? FallbackOrigin { get; private set; }
    public string? FallbackFrameUrl { get; private set; }
    public string StartedAt { get; private set; } = "";
    public AppInfo? Info { get; private set; }
    public string? NoticesUrl { get; private set; }
    public string? BuildFingerprint { get; private set; }

    /// <summary>What each build of the app needs, as data for the page to compare with what this browser can do (a JSON list of target and requires).</summary>
    public string BuildsJson { get; private set; } = "[]";

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var current = await sessions.CurrentAsync(User.UserId(), ct);
        if (current is null) return RedirectToPage("/Index");
        Session = current.Id;

        App = await library.FindItemAsync(current.ItemId, ct);
        if (App is null) return RedirectToPage("/Index");
        if (!await statements.HasActiveAsync(App.Item.Id, User.UserId(), ct)) return RedirectToPage("/Entitlement", new { appId = App.Item.Id });

        // With app ports saved by an admin, this app gets its own port (kept from the first time), so it is its own origin. Without, apps share one.
        PortRange? range = (await ports.GetAsync(ct)).For(Request.IsHttps);
        int? slot = null;
        if (range is not null)
        {
            slot = await ports.EnsureSlotAsync(App.Item.Id, range, ct);
            if (slot is null)
            {
                Error = $"Every app port is already in use by another app ({range.Count} of {range.Count}). An admin can add more ports under Security > App ports, or remove an app.";
                return Page();
            }
        }

        var other = string.IsNullOrWhiteSpace(origin.Host) ? AppAddress.OtherAddress(Request, certificates.Describe()?.Names ?? []) : null;
        var appOrigin = AppAddress.For(Request, origin, range, slot, other);
        var fallback = other is not null && range is not null ? AppAddress.For(Request, origin, range, slot) : null;
        if (appOrigin is null)
        {
            Error = $"Helios serves each app from its own port so it can't reach your sign-in, and app ports are turned off. An admin can turn them on under Security > App ports (or set Helios:AppHost to a second name for this computer, such as apps.home.example).";
            return Page();
        }

        // The app's own address is used only if this computer can reach it itself; otherwise the shared one straight away.
        if (fallback is not null && Uri.TryCreate(appOrigin, UriKind.Absolute, out var own) && !await probe.IsListeningAsync(own.Host.Trim('[', ']'), own.Port, ct))
            (appOrigin, fallback) = (fallback, null);

        // Say so plainly if this app's port isn't open, instead of showing a blank frame.
        if (range is not null && !Anyway && Uri.TryCreate(appOrigin, UriKind.Absolute, out var target) && !await probe.IsListeningAsync(target.Host.Trim('[', ']'), target.Port, ct))
        {
            Error = $"Nothing is listening on {target.Host}:{target.Port}, the port set for this app, so it can't open. An admin needs to make Helios listen on it: add it to the urls setting (Admin > Security > App ports shows the value to copy) or to the reverse proxy, then restart Helios. This check runs on the Helios computer itself, so if you know the port is reachable another way you can open the app anyway.";
            CanTryAnyway = true;
            return Page();
        }

        var plan = await launcher.PlanAsync(App.Item.Id, verifyBuild: true, ct);
        if (plan.Plan is null) { Error = plan.Error; return Page(); }

        var portalOrigin = $"{Request.Scheme}://{Request.Host}";
        if (!LaunchTokens.IsPlainOrigin(portalOrigin))
        {
            Error = "Helios can't open apps from this address because it isn't a plain host name or address. Open Helios by its usual address and try again.";
            return Page();
        }

        var token = tokens.Issue(Session, plan.Plan.Fingerprint, portalOrigin);
        var entry = string.Join('/', plan.Plan.Entry.Split('/').Select(Uri.EscapeDataString));
        FrameUrl = $"{appOrigin}/t/{token}/{entry}";
        AppOrigin = appOrigin;
        SharedAddress = range is null;
        if (fallback is not null) { FallbackOrigin = fallback; FallbackFrameUrl = $"{fallback}/t/{token}/{entry}"; }
        StartedAt = current.StartedAt.ToString("O");
        Info = plan.Plan.Info;
        BuildsJson = System.Text.Json.JsonSerializer.Serialize((plan.Plan.Builds ?? []).Select(b => new { target = b.Target, requires = b.Requires }));
        BuildFingerprint = plan.Plan.Fingerprint;
        if (Info?.Notices is { Length: > 0 } notices)
            NoticesUrl = $"{appOrigin}/t/{token}/{string.Join('/', notices.Split('/').Select(Uri.EscapeDataString))}";
        Insecure = !Request.IsHttps && !(Request.Host.Host is "localhost" or "127.0.0.1" or "[::1]");
        HttpContext.AllowFraming(fallback is null ? appOrigin : $"{appOrigin} {fallback}");
        return Page();
    }
}
