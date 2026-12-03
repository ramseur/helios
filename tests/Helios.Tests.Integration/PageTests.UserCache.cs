// SPDX-License-Identifier: BUSL-1.1
using System.Data.Common;
using System.Net;
using Helios.Host.Auth;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Helios.Tests.Integration;

/// <summary>
/// What the database says about a signed-in person is remembered for a few seconds (plan W15, step 4), so a page and everything it asks for read it once. What must not change: a role
/// change, a new password, signing out everywhere, a removal and accepting the notice apply on the very next request. Each test below first makes sure the person really is
/// being served from memory (no read of the Users table), and only then changes something.
/// </summary>
public sealed partial class PageTests
{
    /// <summary>Counts the commands that read the Users table.</summary>
    private sealed class UsersReadCounter : DbCommandInterceptor
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        private void Note(DbCommand c) { if (c.CommandText.Contains("\"Users\"", StringComparison.Ordinal)) Interlocked.Increment(ref _count); }
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) { Note(command); return result; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default) { Note(command); return ValueTask.FromResult(result); }
    }

    private UsersReadCounter UserCacheHost(MovableClock? clock = null)
    {
        var counter = new UsersReadCounter();
        Host(configure: s =>
        {
            s.AddSingleton<IInterceptor>(counter);
            if (clock is not null) { s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(clock); }
        });
        return counter;
    }

    [Fact]
    public async Task Pages_read_the_person_once_not_once_per_request()
    {
        var counter = UserCacheHost();
        var admin = await SetUpAdminAsync();
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/Help")).StatusCode);        // the first request reads the person
        var before = counter.Count;

        for (var i = 0; i < 20; i++) Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(i % 2 == 0 ? "/Help" : "/")).StatusCode);

        Assert.Equal(before, counter.Count);                                                 // twenty pages, the Users table not read again
    }

    [Fact]
    public async Task A_person_is_read_again_after_the_lifetime()
    {
        var clock = new MovableClock();
        var counter = UserCacheHost(clock);
        var admin = await SetUpAdminAsync();
        await admin.GetAsync("/Help");
        var before = counter.Count;
        await admin.GetAsync("/Help");
        Assert.Equal(before, counter.Count);

        clock.Ahead = UserSnapshotCache.Lifetime + TimeSpan.FromSeconds(1);
        await admin.GetAsync("/Help");

        Assert.True(counter.Count > before, "after its lifetime the person should be read again");
    }

    [Fact]
    public async Task A_demotion_a_removal_and_signing_out_everywhere_apply_on_the_very_next_request_even_while_the_person_is_remembered()
    {
        var counter = UserCacheHost();
        var admin = await SetUpAdminAsync();
        var friend = await AddMemberAsync(admin);
        var friendId = await UserIdAsync("friend");
        async Task Warm(HttpClient c) { await c.GetAsync("/Help"); var n = counter.Count; await c.GetAsync("/Help"); Assert.Equal(n, counter.Count); }   // served from memory

        // promoted, then demoted
        await SubmitAsync(admin, "/Admin/Users", $"/Admin/Users?handler=Role&id={friendId}&admin=true");
        await Warm(friend);
        Assert.Equal(HttpStatusCode.OK, (await friend.GetAsync("/Admin/Users")).StatusCode);
        await Warm(friend);
        await SubmitAsync(admin, "/Admin/Users", $"/Admin/Users?handler=Role&id={friendId}&admin=false");
        Assert.Contains("/AccessDenied", Location(await friend.GetAsync("/Admin/Users")));

        // signed out everywhere (from another device) while remembered
        var laptop = Browser();
        Assert.Equal(HttpStatusCode.Redirect, (await LoginAsync(laptop, "friend", OwnPassword)).StatusCode);
        await Warm(laptop); await Warm(friend);
        await SubmitAsync(friend, "/Account/Settings", "/Account/Settings?handler=SignOutEverywhere");
        Assert.Contains("/Login", Location(await laptop.GetAsync("/")));
        Assert.Contains("/Login", Location(await friend.GetAsync("/")));

        // removed while remembered
        var again = Browser();
        Assert.Equal(HttpStatusCode.Redirect, (await LoginAsync(again, "friend", OwnPassword)).StatusCode);
        await Warm(again);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{friendId}")).StatusCode);
        Assert.Contains("/Login", Location(await again.GetAsync("/")));
    }

    [Fact]
    public async Task Changing_the_look_shows_on_the_very_next_page_even_while_the_person_is_remembered()
    {
        var counter = UserCacheHost();
        var admin = await SetUpAdminAsync();
        await admin.GetAsync("/Help");
        var before = counter.Count;
        Assert.DoesNotContain("data-theme=\"dark\"", await GetAsync(admin, "/Help"));
        Assert.Equal(before, counter.Count);

        await SubmitAsync(admin, "/Account/Settings", "/Account/Settings?handler=Theme", ("theme", "dark"));

        Assert.Contains("data-theme=\"dark\"", await GetAsync(admin, "/Help"));
    }
}
