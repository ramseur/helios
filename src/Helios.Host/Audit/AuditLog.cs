// SPDX-License-Identifier: BUSL-1.1
using System.Globalization;
using System.Text;
using Helios.Data;
using Helios.Domain;
using Microsoft.EntityFrameworkCore;

namespace Helios.Host.Audit;

/// <summary>What the audit page asked to see. Empty fields mean no filter.</summary>
/// <param name="Outcome">"attention" shows only notices and problems (an amber or red dot); empty shows everything.</param>
public sealed record AuditFilter(string? Area = null, string? Actor = null, DateOnly? From = null, DateOnly? To = null, string? Search = null, string? Outcome = null);

public sealed record AuditPage(IReadOnlyList<AuditEntry> Entries, int Total, int PageNumber, int PageSize)
{
    public bool HasNewer => PageNumber > 1;
    public bool HasOlder => PageNumber * PageSize < Total;
}

/// <summary>
/// The audit log: who did what, and when. Entries are only ever added; nobody, including an admin, can edit or delete one.
/// They expire after the retention time the admin chose. A failure to write an entry never stops the action it describes.
/// Passwords, file contents and anything inside a running app are never recorded.
/// </summary>
public sealed class AuditLog(IServiceScopeFactory scopes, TimeProvider clock, ILogger<AuditLog> log)
{
    public const int PageSize = 50;
    public const int ExportLimit = 10_000;
    public const int DefaultRetentionDays = 90;
    private const string RetentionKey = "audit.retentionDays";

    /// <summary>The choices offered for how long entries are kept. 0 means forever.</summary>
    public static readonly IReadOnlyList<(int Days, string Label)> RetentionChoices =
        [(30, "30 days"), (90, "90 days (default)"), (365, "1 year"), (0, "Forever")];

    private DateTime _lastPurge = DateTime.MinValue;

    public async Task RecordAsync(string? actor, string area, string tone, string action, string? details = null)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
            db.AuditEntries.Add(new AuditEntry
            {
                At = clock.GetUtcNow().UtcDateTime,
                Actor = Clean(actor, 64) is { Length: > 0 } a ? a : "(unknown)",
                Area = area,
                Tone = tone,
                Action = Clean(action, 200),
                Details = details is null ? null : Clean(details, 1000),
            });
            await db.SaveChangesAsync();
            await PurgeIfDueAsync(db);
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Couldn't write an audit entry ({Area}: {Action}).", area, action);
        }
    }

    public Task OkAsync(string? actor, string area, string action, string? details = null) => RecordAsync(actor, area, AuditTones.Ok, action, details);
    public Task WarnAsync(string? actor, string area, string action, string? details = null) => RecordAsync(actor, area, AuditTones.Warn, action, details);
    public Task BadAsync(string? actor, string area, string action, string? details = null) => RecordAsync(actor, area, AuditTones.Bad, action, details);

    public async Task<AuditPage> QueryAsync(HeliosDbContext db, AuditFilter filter, int pageNumber, CancellationToken ct)
    {
        await PurgeIfDueAsync(db, ct);
        var query = Filtered(db, filter);
        var total = await query.CountAsync(ct);
        pageNumber = Math.Max(1, pageNumber);
        var entries = await query.OrderByDescending(a => a.Id).Skip((pageNumber - 1) * PageSize).Take(PageSize).ToListAsync(ct);
        return new AuditPage(entries, total, pageNumber, PageSize);
    }

    public const string Attention = "attention";

    /// <summary>How many notices and problems (amber or red) were recorded in the last 24 hours, for the tab and the overview.</summary>
    public async Task<int> AttentionTodayAsync(HeliosDbContext db, CancellationToken ct)
    {
        var since = clock.GetUtcNow().UtcDateTime.AddHours(-24);
        return await db.AuditEntries.AsNoTracking().CountAsync(a => a.Tone != AuditTones.Ok && a.At >= since, ct);
    }

    public async Task<IReadOnlyList<string>> ActorsAsync(HeliosDbContext db, CancellationToken ct) =>
        await db.AuditEntries.AsNoTracking().Select(a => a.Actor).Distinct().OrderBy(a => a).ToListAsync(ct);

    public async Task<int> RetentionDaysAsync(HeliosDbContext db, CancellationToken ct)
    {
        var value = await db.HostSettings.AsNoTracking().Where(h => h.Key == RetentionKey).Select(h => h.Value).SingleOrDefaultAsync(ct);
        return int.TryParse(value, CultureInfo.InvariantCulture, out var days) && RetentionChoices.Any(c => c.Days == days) ? days : DefaultRetentionDays;
    }

    /// <summary>Returns false if the choice isn't one of the offered ones.</summary>
    public async Task<bool> SetRetentionDaysAsync(HeliosDbContext db, int days, CancellationToken ct)
    {
        if (!RetentionChoices.Any(c => c.Days == days)) return false;
        var setting = await db.HostSettings.SingleOrDefaultAsync(h => h.Key == RetentionKey, ct);
        if (setting is null) db.HostSettings.Add(new HostSetting { Key = RetentionKey, Value = days.ToString(CultureInfo.InvariantCulture) });
        else setting.Value = days.ToString(CultureInfo.InvariantCulture);
        await db.SaveChangesAsync(ct);
        _lastPurge = DateTime.MinValue; // apply a shorter time straight away
        await PurgeIfDueAsync(db, ct);
        return true;
    }

    /// <summary>The filtered list as CSV, newest first. Cells that a spreadsheet could read as a formula are defused.</summary>
    public async Task<string> ExportCsvAsync(HeliosDbContext db, AuditFilter filter, CancellationToken ct)
    {
        var rows = await Filtered(db, filter).OrderByDescending(a => a.Id).Take(ExportLimit).ToListAsync(ct);
        var csv = new StringBuilder("When (UTC),Who,Area,Outcome,What happened,Details\r\n");
        foreach (var a in rows)
        {
            csv.Append(Cell(a.At.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(',')
               .Append(Cell(a.Actor)).Append(',').Append(Cell(a.Area)).Append(',')
               .Append(Cell(a.Tone switch { AuditTones.Bad => "Problem", AuditTones.Warn => "Notice", _ => "OK" })).Append(',')
               .Append(Cell(a.Action)).Append(',').Append(Cell(a.Details ?? "")).Append("\r\n");
        }
        return csv.ToString();
    }

    /// <summary>
    /// Every statement people made that they own or license an app, and every Legal Notice acceptance, as CSV. These records are kept after an app or an
    /// account is removed (with the names they were made with), and unlike the audit log they never expire, so this is where they can be read.
    /// </summary>
    public async Task<string> ExportRecordsCsvAsync(HeliosDbContext db, CancellationToken ct)
    {
        var statements = (await db.AppStatements.AsNoTracking().ToListAsync(ct)).OrderBy(s => s.StatedAt).ToList();
        var acceptances = (await db.TermsAcceptances.AsNoTracking().ToListAsync(ct)).OrderBy(a => a.AcceptedAt).ToList();
        var csv = new StringBuilder("Record,Person,App,When (UTC),Legal Notice version,Account or app still there,Ended (UTC),How it ended\r\n");
        static string When(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        foreach (var s in statements)
        {
            var still = s.UserId is not null && s.ItemId is not null ? "yes"
                : s.UserId is null && s.ItemId is null ? "no (both removed)"
                : s.UserId is null ? "no (person removed)" : "no (app removed)";
            var how = s.EndReason ?? (s.RevokedAt is null ? "" : "Ended");
            csv.Append("Statement,").Append(Cell(s.UserName)).Append(',').Append(Cell(s.AppName)).Append(',').Append(When(s.StatedAt)).Append(',')
               .Append(Cell(s.NoticeVersion)).Append(',').Append(still).Append(',').Append(s.RevokedAt is { } ended ? When(ended) : "").Append(',').Append(Cell(how)).Append("\r\n");
        }
        foreach (var a in acceptances)
        {
            csv.Append("Legal Notice accepted,").Append(Cell(a.UserName)).Append(",,").Append(When(a.AcceptedAt)).Append(',').Append(Cell(a.LegalVersion)).Append(',')
               .Append(a.UserId is not null ? "yes" : "no (person removed)").Append(",,\r\n");
        }
        return csv.ToString();
    }

    private static IQueryable<AuditEntry> Filtered(HeliosDbContext db, AuditFilter f)
    {
        var q = db.AuditEntries.AsNoTracking().AsQueryable();
        if (!string.IsNullOrEmpty(f.Area) && AuditAreas.All.Contains(f.Area)) q = q.Where(a => a.Area == f.Area);
        if (!string.IsNullOrEmpty(f.Actor)) q = q.Where(a => a.Actor == f.Actor);
        if (f.Outcome == Attention) q = q.Where(a => a.Tone != AuditTones.Ok);
        if (f.From is { } from) { var start = LocalDayStart(from); q = q.Where(a => a.At >= start); }
        if (f.To is { } to) { var end = LocalDayStart(to.AddDays(1)); q = q.Where(a => a.At < end); }
        if (!string.IsNullOrWhiteSpace(f.Search))
        {
            var like = "%" + EscapeLike(f.Search.Trim()) + "%";
            q = q.Where(a => EF.Functions.Like(a.Action, like, "\\")
                             || (a.Details != null && EF.Functions.Like(a.Details, like, "\\"))
                             || EF.Functions.Like(a.Actor, like, "\\"));
        }
        return q;
    }

    /// <summary>The start of a day on this host's clock, as UTC, so "today" means the admin's today.</summary>
    private static DateTime LocalDayStart(DateOnly day) =>
        new DateTime(day.Year, day.Month, day.Day, 0, 0, 0, DateTimeKind.Local).ToUniversalTime();

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private async Task PurgeIfDueAsync(HeliosDbContext db, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (now - _lastPurge < TimeSpan.FromHours(1)) return;
        _lastPurge = now;

        var days = await RetentionDaysAsync(db, ct);
        if (days <= 0) return;
        var cutoff = now.AddDays(-days);
        await db.AuditEntries.Where(a => a.At < cutoff).ExecuteDeleteAsync(ct);
    }

    /// <summary>One line of plain text: no control characters, no longer than the column.</summary>
    public static string Clean(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, max));
        foreach (var c in text)
        {
            if (sb.Length >= max) break;
            sb.Append(char.IsControl(c) ? ' ' : c);
        }
        return sb.ToString().Trim();
    }

    public static string Cell(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}
