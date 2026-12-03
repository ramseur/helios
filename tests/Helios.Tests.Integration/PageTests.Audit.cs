// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Data;
using Helios.Domain;
using static Helios.Tests.Integration.InstallTestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>The audit log: what gets written, who can read it, filters, export, and how long entries are kept.</summary>
public sealed partial class PageTests
{
    private const string AuditPage = "/Admin/Audit";

    private async Task<List<AuditEntry>> AuditEntriesAsync()
    {
        using var scope = _factory!.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<HeliosDbContext>().AuditEntries.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
    }

    private async Task AddAuditEntryAsync(string actor, string action, DateTime atUtc, string area = AuditAreas.Library, string? details = null)
    {
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
        db.AuditEntries.Add(new AuditEntry { Actor = actor, Area = area, Tone = AuditTones.Ok, Action = action, Details = details, At = atUtc });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Setup_sign_ins_and_user_changes_are_recorded_and_never_include_a_password()
    {
        var admin = await SetUpAdminAsync();
        var friend = await AddMemberAsync(admin); // adds a user, then they sign in, accept the notice, and choose a password
        await LoginAsync(Browser(), "friend", "not the right password");
        await SubmitAsync(admin, "/Admin/Users", $"/Admin/Users?handler=Role&id={await UserIdAsync("friend")}&admin=true");
        await SubmitAsync(friend, "/Account/Settings", "/Account/Logout");

        var entries = await AuditEntriesAsync();
        string Has(string actor, string action) => entries.Single(e => e.Actor == actor && e.Action == action).Details ?? "";

        Assert.Contains("first admin", Has("admin", "Set up this host"));
        Assert.Contains("version", Has("admin", "Accepted the Legal Notice"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("friend (member)", Has("admin", "Added a user"));
        Assert.Contains("friend is now an admin", Has("admin", "Changed a role"));
        Assert.Equal(AuditAreas.Legal, entries.Single(e => e.Actor == "friend" && e.Action == "Accepted the Legal Notice").Area);
        Assert.Single(entries, e => e.Actor == "friend" && e.Action == "Changed their password");
        Assert.Single(entries, e => e.Actor == "friend" && e.Action == "Signed out");

        var failed = entries.Single(e => e.Action == "Failed sign-in");
        Assert.Equal("(unknown)", failed.Actor);
        Assert.Equal(AuditTones.Bad, failed.Tone);
        Assert.Contains("friend", failed.Details);

        // No entry holds any password that was typed during the test.
        var everything = string.Join('\n', entries.Select(e => $"{e.Actor} {e.Action} {e.Details}"));
        foreach (var secret in new[] { AdminPassword, StarterPassword, OwnPassword, "not the right password" })
            Assert.DoesNotContain(secret, everything);
    }

    [Fact]
    public async Task Library_and_provider_changes_are_recorded()
    {
        AddRelease(_releases, _downloads, "v1", Day1, FakeProviderZip("v1"));
        var library = LibraryHost();
        var admin = await SetUpAdminAsync();
        await InstallThroughPagesAsync(admin);
        await AddAppAsync(admin, "Hollow Meridian", Path.Combine(library, "Hollow Meridian"));
        await SubmitAsync(admin, "/Admin/Library", "/Admin/Library?handler=Remove&id=1");

        var entries = await AuditEntriesAsync();
        Assert.Contains("fakeprov v1", entries.Single(e => e.Action == "Installed a provider").Details);
        Assert.Contains("checksum matched", entries.Single(e => e.Action == "Installed a provider").Details);
        Assert.Contains(library, entries.Single(e => e.Action == "Added an app").Details);
        Assert.Contains("Hollow Meridian", entries.Single(e => e.Action == "Added an app").Details);
        Assert.Contains("Hollow Meridian", entries.Single(e => e.Action == "Removed an app").Details);
        Assert.All(entries.Where(e => e.Action is "Installed a provider"), e => Assert.Equal(AuditAreas.Providers, e.Area));
    }

    [Fact]
    public async Task Only_admins_can_see_export_or_configure_the_audit_log()
    {
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(AuditPage)).StatusCode);
        Assert.Contains("href=\"/Admin/Audit\"", await GetAsync(admin, "/"));
        Assert.DoesNotContain("href=\"/Admin/Audit\"", await GetAsync(member, "/"));

        Assert.Contains("/AccessDenied", Location(await member.GetAsync(AuditPage)));
        Assert.Contains("/AccessDenied", Location(await member.GetAsync($"{AuditPage}?handler=Export")));
        var keep = await SubmitAsync(member, "/Account/Settings", $"{AuditPage}?handler=Keep", ("Keep", "0"));
        Assert.Contains("/AccessDenied", Location(keep));
        Assert.Contains("/Login", Location(await Browser().GetAsync(AuditPage))); // signed-out visitors are sent to sign in
    }

    [Fact]
    public async Task The_log_can_be_filtered_by_area_person_date_and_search_text()
    {
        var admin = await SetUpAdminAsync();
        var now = DateTime.UtcNow;
        await AddAuditEntryAsync("sam", "Started an app", now.AddDays(-5), AuditAreas.Apps, "Ember Drift");
        await AddAuditEntryAsync("sam", "Signed in", now.AddDays(-5), AuditAreas.SignIns, "From 10.0.0.9");
        await AddAuditEntryAsync("kai", "Added an app", now.AddDays(-1), AuditAreas.Library, "Nova Courier");

        var playing = await GetAsync(admin, $"{AuditPage}?what=Apps");
        Assert.Contains("Ember Drift", playing);
        Assert.DoesNotContain("Nova Courier", playing);

        var kai = await GetAsync(admin, $"{AuditPage}?who=kai");
        Assert.Contains("Nova Courier", kai);
        Assert.DoesNotContain("Ember Drift", kai);

        var search = await GetAsync(admin, $"{AuditPage}?q=nova");
        Assert.Contains("Nova Courier", search);
        Assert.DoesNotContain("Ember Drift", search);

        var since = DateOnly.FromDateTime(DateTime.Now.AddDays(-2)).ToString("yyyy-MM-dd");
        var recent = await GetAsync(admin, $"{AuditPage}?from={since}");
        Assert.Contains("Nova Courier", recent);
        Assert.DoesNotContain("Ember Drift", recent);

        var none = await GetAsync(admin, $"{AuditPage}?q=nothing-like-this");
        Assert.Contains("No entries match", none);

        // Characters meant for the database's pattern matching are searched for literally.
        Assert.Contains("No entries match", await GetAsync(admin, $"{AuditPage}?q=%25"));
    }

    [Fact]
    public async Task Entries_are_paged_newest_first()
    {
        var admin = await SetUpAdminAsync();
        await WaitForSystemEntriesAsync(e => e.Action == "Helios started"); // written in the background shortly after start-up, so wait for it before counting
        for (var i = 1; i <= 55; i++) await AddAuditEntryAsync("sam", $"Thing number {i:00}", DateTime.UtcNow, details: "x");

        var first = await GetAsync(admin, AuditPage);
        Assert.Contains("Thing number 55", first);
        Assert.DoesNotContain("Thing number 03", first);
        Assert.Contains("of 58 entries", first); // 55 plus the two entries written by setting up the host and "Helios started"
        var second = await GetAsync(admin, $"{AuditPage}?p=2");
        Assert.Contains("Thing number 03", second);
        Assert.DoesNotContain("Thing number 55", second);
    }

    [Fact]
    public async Task Export_gives_a_csv_of_the_filtered_list_and_defuses_spreadsheet_formulas()
    {
        var admin = await SetUpAdminAsync();
        await AddAuditEntryAsync("sam", "=HYPERLINK(\"http://evil\")", DateTime.UtcNow, AuditAreas.Library, "a, \"quoted\" detail");
        await AddAuditEntryAsync("kai", "Added an app", DateTime.UtcNow, AuditAreas.Library, "Nova Courier");

        var response = await admin.GetAsync($"{AuditPage}?handler=Export&who=sam");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
        Assert.StartsWith("helios-audit-", response.Content.Headers.ContentDisposition!.FileName);
        var csv = await response.Content.ReadAsStringAsync();

        Assert.Contains("When (UTC),Who,Area,Outcome,What happened,Details", csv);
        Assert.Contains("'=HYPERLINK(\"\"http://evil\"\")", csv); // a leading apostrophe stops it being read as a formula
        Assert.Contains("\"a, \"\"quoted\"\" detail\"", csv);
        Assert.DoesNotContain("Nova Courier", csv); // only what the filter shows
    }

    [Fact]
    public async Task How_long_entries_are_kept_can_be_chosen_and_older_entries_are_removed()
    {
        var admin = await SetUpAdminAsync();
        await AddAuditEntryAsync("sam", "Very old thing", DateTime.UtcNow.AddDays(-60));
        await AddAuditEntryAsync("sam", "Recent thing", DateTime.UtcNow.AddDays(-2));
        Assert.Contains("Very old thing", await GetAsync(admin, AuditPage)); // the default of 90 days keeps it

        var saved = await SubmitAsync(admin, AuditPage, $"{AuditPage}?handler=Keep", ("Keep", "30"));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var page = await GetAsync(admin, AuditPage);
        Assert.DoesNotContain("Very old thing", page);
        Assert.Contains("Recent thing", page);
        Assert.Contains("<option value=\"30\" selected", page);

        var refused = await SubmitAsync(admin, AuditPage, $"{AuditPage}?handler=Keep", ("Keep", "7"));
        Assert.Contains("Choose one of the listed times", await GetAsync(admin, Location(refused)));
        Assert.Contains("<option value=\"30\" selected", await GetAsync(admin, AuditPage)); // unchanged

        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Changed how long the audit log is kept");
    }

    [Fact]
    public async Task The_page_offers_no_way_to_edit_or_delete_an_entry()
    {
        var admin = await SetUpAdminAsync();
        var page = await GetAsync(admin, AuditPage);
        Assert.DoesNotContain("handler=Delete", page);
        Assert.DoesNotContain("handler=Remove", page);
        foreach (var handler in new[] { "Delete", "Remove", "Clear", "Edit" })
        {
            var attempt = await SubmitAsync(admin, AuditPage, $"{AuditPage}?handler={handler}");
            Assert.NotEqual(HttpStatusCode.NoContent, attempt.StatusCode);
            Assert.NotEmpty(await AuditEntriesAsync());
        }
    }
}
