// SPDX-License-Identifier: BUSL-1.1
using System.Text;
using Helios.Data;
using Helios.Host.Audit;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages.Admin.Audit;

/// <summary>Admin-only: read the audit log, filter it, export it, and choose how long entries are kept. Entries can't be edited or deleted here.</summary>
public sealed class IndexModel(HeliosDbContext db, AuditLog audit, TimeProvider clock) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? What { get; set; }
    [BindProperty(SupportsGet = true)] public string? Who { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? From { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? To { get; set; }
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    /// <summary>"attention" for the Needs attention tab (notices and problems only); empty for everything.</summary>
    [BindProperty(SupportsGet = true)] public string? Outcome { get; set; }
    [BindProperty(SupportsGet = true)] public int P { get; set; } = 1;
    [BindProperty] public int Keep { get; set; }

    public AuditPage Result { get; private set; } = new([], 0, 1, AuditLog.PageSize);
    public IReadOnlyList<string> Actors { get; private set; } = [];
    public int RetentionDays { get; private set; }
    /// <summary>Notices and problems recorded in the last 24 hours, shown on the Needs attention tab.</summary>
    public int AttentionToday { get; private set; }
    public bool OnlyAttention => Outcome == AuditLog.Attention;
    public bool Filtered => What is { Length: > 0 } || Who is { Length: > 0 } || From is not null || To is not null || Q is { Length: > 0 } || OnlyAttention;

    private AuditFilter Filter => new(What, Who, From, To, Q, OnlyAttention ? AuditLog.Attention : null);

    public async Task OnGetAsync(CancellationToken ct) => await LoadAsync(ct);

    public async Task<IActionResult> OnGetExportAsync(CancellationToken ct)
    {
        var csv = await audit.ExportCsvAsync(db, Filter, ct);
        Response.Headers.CacheControl = "no-store";
        // The file name is fixed text: nothing typed into the filters is put in it.
        return File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray(), "text/csv", $"helios-audit-{clock.GetLocalNow():yyyyMMdd-HHmm}.csv");
    }

    public async Task<IActionResult> OnGetRecordsAsync(CancellationToken ct)
    {
        var csv = await audit.ExportRecordsCsvAsync(db, ct);
        Response.Headers.CacheControl = "no-store";
        return File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray(), "text/csv", $"helios-statements-{clock.GetLocalNow():yyyyMMdd-HHmm}.csv");
    }

    public async Task<IActionResult> OnPostKeepAsync(CancellationToken ct)
    {
        if (await audit.SetRetentionDaysAsync(db, Keep, ct))
        {
            await audit.OkAsync(User.Identity!.Name, Helios.Domain.AuditAreas.Users, "Changed how long the audit log is kept", AuditLog.RetentionChoices.First(c => c.Days == Keep).Label.Replace(" (default)", ""));
            TempData["Message"] = "Saved. Older entries are removed automatically.";
        }
        else
        {
            TempData["Error"] = "Choose one of the listed times.";
        }

        return RedirectToPage();
    }

    /// <summary>"Today", "Yesterday", or the date, on this host's clock.</summary>
    public string DayLabel(DateTime utc)
    {
        var day = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.Local).Date;
        var today = clock.GetLocalNow().Date;
        return day == today ? "Today" : day == today.AddDays(-1) ? "Yesterday" : day.ToString("MMM d, yyyy");
    }

    public static string Time(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.Local).ToString("HH:mm");

    private async Task LoadAsync(CancellationToken ct)
    {
        Result = await audit.QueryAsync(db, Filter, P, ct);
        Actors = await audit.ActorsAsync(db, ct);
        RetentionDays = await audit.RetentionDaysAsync(db, ct);
        AttentionToday = await audit.AttentionTodayAsync(db, ct);
        Keep = RetentionDays;
    }
}
