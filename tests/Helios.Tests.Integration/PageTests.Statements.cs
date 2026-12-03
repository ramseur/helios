// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.RegularExpressions;
using Helios.Data;
using Helios.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>Each person states once per app that they own or license it before first opening it; admins can revoke, people can withdraw.</summary>
public sealed partial class PageTests
{
    private async Task<(HttpClient Admin, HttpClient Member, int AppId)> AppAndMemberAsync()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        await AddAppAsync(admin, "Hollow Meridian", Path.Combine(apps, "Hollow Meridian"));
        var member = await AddMemberAsync(admin);
        return (admin, member, (await ItemsAsync()).Single().Id);
    }

    private async Task<List<AppStatement>> StatementsAsync()
    {
        using var scope = _factory!.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<HeliosDbContext>().AppStatements.AsNoTracking().ToListAsync();
    }

    private static Task<HttpResponseMessage> StateAsync(HttpClient person, int appId, bool owns = true) =>
        SubmitAsync(person, $"/Entitlement?appId={appId}", $"/Entitlement?appId={appId}", owns ? [("Owns", "true")] : []);

    /// <summary>"Confirm and open" opens the app, so this ends the session that opened: for a test that wants an app that is stated but not running.</summary>
    private static async Task EndOpenSessionAsync(HttpClient person)
    {
        var open = Regex.Match(await GetAsync(person, "/"), @"sessionId=(\d+)");
        if (open.Success) await SubmitAsync(person, "/", $"/?handler=End&sessionId={open.Groups[1].Value}");
    }

    [Fact]
    public async Task The_database_allows_one_active_statement_and_one_open_session_per_person_so_a_double_submit_cannot_leave_one_behind()
    {
        var (_, _, id) = await AppAndMemberAsync();
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
        var userId = db.Users.Single(u => u.UserName == "friend").Id;
        var statements = scope.ServiceProvider.GetRequiredService<Helios.Host.Library.StatementService>();
        var sessions = scope.ServiceProvider.GetRequiredService<Helios.Host.Library.SessionService>();

        Assert.True(await statements.StateAsync(id, userId, default));
        Assert.False(await statements.StateAsync(id, userId, default));                // already stated: nothing added
        db.AppStatements.Add(new AppStatement { ItemId = id, UserId = userId, StatedAt = DateTimeOffset.UtcNow, NoticeVersion = "x" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());       // a second submit that slipped past the check is stopped by the database
        db.ChangeTracker.Clear();

        var (first, _) = await sessions.OpenAsync(userId, id, null, default);
        var (again, _) = await sessions.OpenAsync(userId, id, null, default);
        Assert.Equal(first.Id, again.Id);                                              // opening it twice is one session
        db.AppSessions.Add(new AppSession { ItemId = id, UserId = userId, StartedAt = DateTimeOffset.UtcNow });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());       // a second open one is refused by the database
    }

    [Fact]
    public async Task Finished_sessions_older_than_six_months_are_removed_and_open_and_recent_ones_are_kept()
    {
        var (_, _, id) = await AppAndMemberAsync();
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
        var sessions = scope.ServiceProvider.GetRequiredService<Helios.Host.Library.SessionService>();
        var userId = db.Users.Single(u => u.UserName == "friend").Id;
        var now = DateTimeOffset.UtcNow;
        db.AppSessions.AddRange(
            new AppSession { UserId = userId, ItemId = id, StartedAt = now.AddDays(-400), EndedAt = now.AddDays(-399), EndReason = "old" },
            new AppSession { UserId = userId, ItemId = id, StartedAt = now.AddDays(-200), EndedAt = now.AddDays(-199), EndReason = "old" },
            new AppSession { UserId = userId, ItemId = id, StartedAt = now.AddDays(-10), EndedAt = now.AddDays(-9), EndReason = "recent" });
        await db.SaveChangesAsync();
        var (open, _) = await sessions.OpenAsync(userId, id, null, default);   // an open session has no end date

        Assert.Equal(2, await sessions.PruneAsync(default, force: true));
        Assert.Equal(["recent"], db.AppSessions.AsNoTracking().Where(s => s.EndReason == "recent").Select(s => s.EndReason).ToList());
        Assert.Equal(2, db.AppSessions.AsNoTracking().Count());                // the recent finished one and the open one
        Assert.Contains(db.AppSessions.AsNoTracking().ToList(), s => s.Id == open.Id && s.EndedAt == null);
        Assert.Equal(0, await sessions.PruneAsync(default));                   // not again within the same half day
    }

    [Fact]
    public async Task Removing_an_app_keeps_what_people_stated_about_it_with_the_apps_name_and_ends_it()
    {
        var (admin, member, id) = await AppAndMemberAsync();
        await StateAsync(member, id);
        Assert.Single(await StatementsAsync());

        await SubmitAsync(admin, "/Admin/Library", $"/Admin/Library?handler=Remove&id={id}");
        Assert.Empty(await ItemsAsync());

        var kept = Assert.Single(await StatementsAsync());
        Assert.Null(kept.ItemId);                                     // the app is gone
        Assert.Equal("Hollow Meridian", kept.AppName);                // but the record still says which app
        Assert.Equal("friend", kept.UserName);
        Assert.NotNull(kept.UserId);                                  // the person is still there
        Assert.NotNull(kept.RevokedAt);                               // nothing is left to open, so it has ended
        Assert.Equal("The app was removed", kept.EndReason);
    }

    [Fact]
    public async Task Removing_a_person_keeps_their_statements_and_their_Legal_Notice_acceptance_with_their_name()
    {
        var (admin, member, id) = await AppAndMemberAsync();
        await StateAsync(member, id);
        int friendId;
        using (var scope = _factory!.Services.CreateScope()) friendId = scope.ServiceProvider.GetRequiredService<HeliosDbContext>().Users.Single(u => u.UserName == "friend").Id;

        await SubmitAsync(admin, "/Admin/Users", $"/Admin/Users?handler=Remove&id={friendId}");

        using var check = _factory!.Services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<HeliosDbContext>();
        Assert.DoesNotContain(db.Users, u => u.UserName == "friend");
        var statement = Assert.Single(await StatementsAsync());
        Assert.Null(statement.UserId);
        Assert.Equal("friend", statement.UserName);
        Assert.Equal("Hollow Meridian", statement.AppName);
        Assert.NotNull(statement.ItemId);                             // the app is still there
        Assert.Equal("The person was removed", statement.EndReason);
        var accepted = db.TermsAcceptances.AsNoTracking().Where(t => t.UserName == "friend").ToList();
        Assert.NotEmpty(accepted);
        Assert.All(accepted, t => Assert.Null(t.UserId));
    }

    [Fact]
    public async Task The_statements_and_acceptances_export_lists_them_including_those_for_removed_apps_and_people_and_is_for_admins_only()
    {
        var (admin, member, id) = await AppAndMemberAsync();
        await StateAsync(member, id);
        await SubmitAsync(admin, "/Admin/Library", $"/Admin/Library?handler=Remove&id={id}");

        var csv = await GetAsync(admin, "/Admin/Audit?handler=Records");
        Assert.Contains("Record,Person,App,When (UTC)", csv);
        Assert.Contains("Statement,friend,Hollow Meridian,", csv);
        Assert.Contains("no (app removed)", csv);
        Assert.Contains("The app was removed", csv);
        Assert.Contains("Legal Notice accepted,admin,", csv);
        Assert.Contains("Legal Notice accepted,friend,", csv);

        Assert.NotEqual(HttpStatusCode.OK, (await member.GetAsync("/Admin/Audit?handler=Records")).StatusCode);
    }

    [Fact]
    public async Task Opening_an_app_the_first_time_asks_for_the_statement_and_records_it_once()
    {
        var (_, member, id) = await AppAndMemberAsync();

        var first = await member.GetAsync($"/?appId={id}");
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal($"/Entitlement?appId={id}", Location(first));

        var ask = await GetAsync(member, $"/Entitlement?appId={id}");
        Assert.Contains("Before you open Hollow Meridian", ask);
        Assert.Contains("I own or license Hollow Meridian", ask);
        Assert.Contains("WebAssembly", ask);

        var unticked = await StateAsync(member, id, owns: false);
        Assert.Equal(HttpStatusCode.OK, unticked.StatusCode);
        Assert.Empty(await StatementsAsync());

        var stated = await StateAsync(member, id);
        Assert.Equal(HttpStatusCode.Redirect, stated.StatusCode);
        Assert.Equal("/Launch", Location(stated));                       // "Confirm and open" opens the app: straight to it, not back to the Library
        Assert.Contains(">End<", await GetAsync(member, "/"));         // and it is open (a session was recorded)

        Assert.Contains("Hollow Meridian", await GetAsync(member, $"/?appId={id}"));
        var again = await member.GetAsync($"/Entitlement?appId={id}"); // asked once per app
        Assert.Equal($"/?appId={id}", Location(again));

        var statement = Assert.Single(await StatementsAsync());
        Assert.Equal(LegalNotice.CurrentVersion, statement.NoticeVersion);
        Assert.Null(statement.RevokedAt);
        var entry = (await AuditEntriesAsync()).Single(e => e.Action == "Stated they own or license an app");
        Assert.Equal(AuditAreas.Apps, entry.Area);
        Assert.Equal("friend", entry.Actor);
        Assert.Contains("Hollow Meridian", entry.Details);
    }

    [Fact]
    public async Task An_unknown_app_has_no_statement_page()
    {
        var (_, member, _) = await AppAndMemberAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync("/Entitlement?appId=999")).StatusCode);
    }

    [Fact]
    public async Task An_admin_sees_who_stated_and_can_revoke_which_asks_that_person_again()
    {
        var (admin, member, id) = await AppAndMemberAsync();
        await StateAsync(member, id);
        var statementId = (await StatementsAsync()).Single().Id;

        Assert.Contains($"/Admin/Library/Statements?id={id}", await GetAsync(admin, "/Admin/Library"));
        var list = await GetAsync(admin, $"/Admin/Library/Statements?id={id}");
        Assert.Contains("Statements: Hollow Meridian", list);
        Assert.Contains("friend", list);
        Assert.Contains("Not stated yet", list); // the admin has not stated it for themselves
        Assert.Contains("stated they have the right to host it", list);

        var revoked = await SubmitAsync(admin, $"/Admin/Library/Statements?id={id}", $"/Admin/Library/Statements?id={id}&handler=Revoke&statementId={statementId}");
        Assert.Equal(HttpStatusCode.Redirect, revoked.StatusCode);

        var row = (await StatementsAsync()).Single();
        Assert.NotNull(row.RevokedAt);
        Assert.NotNull(row.RevokedByUserId);
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Revoked a statement" && e.Area == AuditAreas.Apps && e.Details!.Contains("friend"));
        Assert.Equal($"/Entitlement?appId={id}", Location(await member.GetAsync($"/?appId={id}")));
    }

    [Fact]
    public async Task Members_cannot_see_or_revoke_statements()
    {
        var (_, member, id) = await AppAndMemberAsync();
        await StateAsync(member, id);
        var statementId = (await StatementsAsync()).Single().Id;

        Assert.NotEqual(HttpStatusCode.OK, (await member.GetAsync($"/Admin/Library/Statements?id={id}")).StatusCode);
        var forged = await SubmitAsync(member, "/Account/Settings", $"/Admin/Library/Statements?id={id}&handler=Revoke&statementId={statementId}");
        Assert.Contains("/AccessDenied", Location(forged));
        Assert.Null((await StatementsAsync()).Single().RevokedAt);
    }

    [Fact]
    public async Task A_person_sees_their_statements_in_My_settings_and_can_withdraw_one()
    {
        var (admin, member, id) = await AppAndMemberAsync();
        await StateAsync(member, id);
        await StateAsync(admin, id);

        var settings = await GetAsync(member, "/Account/Settings");
        Assert.Contains("My statements", settings);
        Assert.Contains("Hollow Meridian", settings);

        var friendId = await UserIdAsync("friend");
        var mine = (await StatementsAsync()).Single(s => s.UserId == friendId);
        var withdrawn = await SubmitAsync(member, "/Account/Settings", $"/Account/Settings?handler=Withdraw&statementId={mine.Id}");
        Assert.Equal(HttpStatusCode.Redirect, withdrawn.StatusCode);
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Withdrew a statement" && e.Actor == "friend");
        Assert.Equal($"/Entitlement?appId={id}", Location(await member.GetAsync($"/?appId={id}")));

        // Someone else's statement can't be withdrawn: the admin's stays.
        var adminsId = (await StatementsAsync()).Single(s => s.Id != mine.Id).Id;
        await SubmitAsync(member, "/Account/Settings", $"/Account/Settings?handler=Withdraw&statementId={adminsId}");
        Assert.Null((await StatementsAsync()).Single(s => s.Id == adminsId).RevokedAt);
    }

}
