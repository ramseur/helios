// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Auth;
using Helios.Host.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages;

/// <summary>What the Settings panel of one app in the Library needs: which app, its name, and whether its session is open (the wording changes).</summary>
public sealed record AppSettingsModel(int Id, string Name, bool Running, long? KeepsUpTo = null);

/// <summary>Where one app is for this person: open now, opened before (with when), or not opened yet (with whether they have stated they own or license it).</summary>
public enum CardState { Running, Recent, New }

/// <summary>One card of the Library: the app, where it is for this person, and the session when it is open.</summary>
public sealed record LibraryCard(ItemRow Row, CardState State, DateTimeOffset? LastOpened, SessionRow? Session, bool Stated);

/// <summary>
/// The Library is the one home (plan W20): one catalog of every app the person can open, each card saying where that app is (running with its start time and End, played
/// before with when, or not opened yet), with a Settings panel for every app that has been opened. Apps run in the person's own browser; the host records opens and ends.
/// One app at a time for now: opening another closes the first.
/// </summary>
public sealed class IndexModel(LibraryService library, StatementService statements, SessionService sessions, Helios.Host.Audit.AuditLog audit,
    BuildCache builds, DownloadSettingsStore downloads, KeepWarning warning, AppOpener opener,
    LaunchTokens tokens, AppOriginOptions origin, AppPortSettings ports, IPortProbe probe, CertificateStore certificates) : PageModel
{
    /// <summary>An app the person was just sent here for (after stating they own it, or from an old link); its Settings panel is drawn too.</summary>
    [BindProperty(SupportsGet = true)] public int? AppId { get; set; }

    /// <summary>Every app the person can open: what is running first, then what was opened most recently, then the rest by name.</summary>
    public IReadOnlyList<LibraryCard> Apps { get; private set; } = [];

    public SessionRow? Current { get; private set; }
    public ItemRow? Selected { get; private set; }

    /// <summary>The categories that have at least one app, for the filter tabs.</summary>
    public IReadOnlyList<string> Categories { get; private set; } = [];

    /// <summary>Apps that are in the library but can't be opened yet (build not approved, folder missing, and so on). They are left off this page; Manage Library shows them.</summary>
    public int Hidden { get; private set; }

    public bool IsAdmin => User.Is(HeliosClaims.IsAdmin);

    /// <summary>
    /// How much the picked app can leave on this device so it starts faster next time, when that is big enough to say so before opening it (and keeping is switched
    /// on for the host); null otherwise. An estimate from the app's build.
    /// </summary>
    public long? KeepsUpTo { get; private set; }

    /// <summary>The apps whose Settings panel is drawn: the open one, the ones opened before, and the one just picked.</summary>
    public IEnumerable<LibraryCard> WithSettings => Apps.Where(c => c.Stated && (c.State != CardState.New || c.Row.Item.Id == Selected?.Item.Id));

    /// <summary>A stable cover colour (c1 to c8) from the app's name. Real artwork comes later.</summary>
    public static string CoverClass(string name)
    {
        var sum = 0;
        foreach (var ch in name) sum = (sum * 31 + ch) & 0x7fffffff;
        return "c" + (sum % 8 + 1);
    }

    /// <summary>When an app was last opened, in words a person uses: today, yesterday, or the date.</summary>
    public static string PlayedText(DateTimeOffset opened, DateTimeOffset now)
    {
        var day = opened.ToLocalTime().Date;
        var today = now.ToLocalTime().Date;
        if (day == today) return "Played today";
        if (day == today.AddDays(-1)) return "Played yesterday";
        return "Played " + day.ToString("MMM d", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string Size(long bytes) => KeptEstimate.Text(bytes);

    /// <summary>Shows the Library; a person sent here for an app they haven't stated they own or license is asked first.</summary>
    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var userId = User.UserId();
        if (AppId is int id)
        {
            Selected = await library.FindItemAsync(id, ct);
            if (Selected is not null && !await statements.HasActiveAsync(id, userId, ct))
                return RedirectToPage("/Entitlement", new { appId = id });
            if (Selected is { Status.Playable: true } && downloads.Current.KeepInBrowsers && KeptEstimate.MostKept(builds.Manifest(Selected.Item.AppFolder)) is { } most && most >= warning.Bytes)
                KeepsUpTo = most;
        }

        var all = await library.ListItemsAsync(ct);
        var playable = all.Where(a => a.Status.Playable).ToList();
        Hidden = all.Count - playable.Count;

        Current = await sessions.CurrentAsync(userId, ct);
        if (Current is not null)
        {
            // An app that can't be opened any more (its build is no longer the approved one, its folder is gone) is not left running here.
            var row = all.FirstOrDefault(a => a.Item.Id == Current.ItemId);
            if (row is null || !row.Status.Playable)
            {
                var closed = Current;
                Current = null;
                if (await sessions.EndAsync(closed.Id, userId, ct, SessionService.NoLongerOpenable) is not null)
                {
                    await audit.WarnAsync(User.Identity!.Name, AuditAreas.Apps, "Ended a session", $"{closed.AppName}: {SessionService.NoLongerOpenable.ToLowerInvariant()}" + (row is null ? "" : $" ({row.Status.Text.ToLowerInvariant()})"));
                    TempData["Error"] = $"{closed.AppName} was closed because it can't be opened any more" + (row is null ? "." : $": {row.Status.Text.ToLowerInvariant()}.");
                }
            }
        }

        var recentOpens = await sessions.RecentOpensAsync(userId, 200, ct);   // newest first
        var opens = recentOpens.ToDictionary(o => o.ItemId, o => o.LastOpened);
        var order = recentOpens.Select(o => o.ItemId).ToList();
        var cards = new List<LibraryCard>();
        foreach (var row in playable)
        {
            var stated = await statements.HasActiveAsync(row.Item.Id, userId, ct);
            if (Current is not null && row.Item.Id == Current.ItemId) cards.Add(new LibraryCard(row, CardState.Running, Current.StartedAt, Current, stated));
            else if (opens.TryGetValue(row.Item.Id, out var when)) cards.Add(new LibraryCard(row, CardState.Recent, when, null, stated));
            else cards.Add(new LibraryCard(row, CardState.New, null, null, stated));
        }
        Apps = cards
            .OrderBy(c => c.State)
            .ThenBy(c => c.State == CardState.Recent ? order.IndexOf(c.Row.Item.Id) : 0)
            .ThenBy(c => c.Row.Item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Categories = Apps.Select(a => a.Row.Item.Category).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

        // The Settings panels read what each listed app keeps from its own address (a hidden frame, see StorageAsync), so this page may frame those addresses and no others.
        var origins = new List<string>();
        foreach (var card in WithSettings)
            if (await StorageAddressAsync(card.Row.Item.Id, ct) is { Origin: { } o }) origins.Add(o);
        HttpContext.AllowStorageFrames(origins);
        return Page();
    }

    /// <summary>Where this app's browser storage lives for this visit: its own address (the one Launch uses), or none yet when it has never been given a port.</summary>
    private async Task<(string? Origin, bool Shared, bool NeverOpened)> StorageAddressAsync(int itemId, CancellationToken ct)
    {
        var range = (await ports.GetAsync(ct)).For(Request.IsHttps);
        int? slot = null;
        if (range is not null)
        {
            slot = await ports.SlotOfAsync(itemId, ct);
            if (slot is null) return (null, false, true);
        }
        var other = string.IsNullOrWhiteSpace(origin.Host) ? AppAddress.OtherAddress(Request, certificates.Describe()?.Names ?? []) : null;
        var appOrigin = AppAddress.For(Request, origin, range, slot, other);
        var fallback = other is not null && range is not null ? AppAddress.For(Request, origin, range, slot) : null;
        if (appOrigin is not null && fallback is not null && Uri.TryCreate(appOrigin, UriKind.Absolute, out var own) && !await probe.IsListeningAsync(own.Host.Trim('[', ']'), own.Port, ct))
            appOrigin = fallback;
        return (appOrigin, range is null, false);
    }

    /// <summary>
    /// The Settings panel asks for the address of an app's storage page: one short-lived settings token for this person and this app, and where to find the page. The person must
    /// have stated they own or license the app. Nothing here starts the app or reads its files.
    /// </summary>
    public async Task<IActionResult> OnGetStorageAsync(int appId, CancellationToken ct)
    {
        if (await library.FindItemAsync(appId, ct) is not { Status.Playable: true } || !await statements.HasActiveAsync(appId, User.UserId(), ct)) return NotFound();
        var (appOrigin, shared, never) = await StorageAddressAsync(appId, ct);
        if (never) return new JsonResult(new { empty = true });
        var portalOrigin = $"{Request.Scheme}://{Request.Host}";
        if (appOrigin is null || !LaunchTokens.IsPlainOrigin(portalOrigin)) return new JsonResult(new { unavailable = true });
        return new JsonResult(new { url = $"{appOrigin}/t/{tokens.IssueSettings(User.UserId(), appId, portalOrigin)}/{AppOriginMiddleware.StoragePath}", origin = appOrigin, shared });
    }

    /// <summary>Opens the app: records a session (ending the person's other one) and goes to the launch page.</summary>
    public async Task<IActionResult> OnPostOpenAsync(int appId, CancellationToken ct)
    {
        var result = await opener.OpenAsync(User.UserId(), User.Identity!.Name, appId, ct);
        switch (result.Outcome)
        {
            case OpenOutcome.NotFound: return NotFound();
            case OpenOutcome.NeedsStatement: return RedirectToPage("/Entitlement", new { appId });
            case OpenOutcome.NotOpenable:
                TempData["Error"] = $"{result.Row!.Item.Name} can't be opened right now.";
                return RedirectToPage(new { appId });
            default: return RedirectToPage("/Launch");
        }
    }

    public async Task<IActionResult> OnPostEndAsync(int sessionId, CancellationToken ct)
    {
        var ended = await sessions.EndAsync(sessionId, User.UserId(), ct);
        if (ended is null) TempData["Error"] = "That session isn't open.";
        else
        {
            await audit.OkAsync(User.Identity!.Name, AuditAreas.Apps, "Ended a session", $"{ended.AppName}: {SessionService.EndedByPerson.ToLowerInvariant()}");
            TempData["Message"] = $"{ended.AppName} was closed.";
        }
        return RedirectToPage();
    }
}
