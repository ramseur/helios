// SPDX-License-Identifier: BUSL-1.1
using System.Data.Common;
using System.Net;
using Helios.Host.Library;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Helios.Tests.Integration;

/// <summary>
/// A launch token's checks are remembered for a few seconds (plan W15, step 1), so a burst of file requests reads the database once. What must not change: taking access
/// away is instant. Every test below makes sure the grant really is remembered first (the second request asks the database nothing), and only then takes access away.
/// </summary>
public sealed partial class PageTests
{
    /// <summary>Counts every command the database is asked to run.</summary>
    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) { Interlocked.Increment(ref _count); return result; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default) { Interlocked.Increment(ref _count); return ValueTask.FromResult(result); }
        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result) { Interlocked.Increment(ref _count); return result; }
        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken ct = default) { Interlocked.Increment(ref _count); return ValueTask.FromResult(result); }
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) { Interlocked.Increment(ref _count); return result; }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default) { Interlocked.Increment(ref _count); return ValueTask.FromResult(result); }
    }

    /// <summary>A clock whose timestamps (what the grant cache measures its lifetime with) can be moved on; dates and times stay real.</summary>
    private sealed class MovableClock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }
        public override long GetTimestamp() => base.GetTimestamp() + (long)(Ahead.TotalSeconds * TimestampFrequency);
    }

    /// <summary>A host with a library, a command counter and a clock that can be moved on. Returns the apps folder.</summary>
    private string GrantHost(CommandCounter counter, MovableClock clock) => LibraryHost(s =>
    {
        s.AddSingleton<IInterceptor>(counter);
        s.RemoveAll<TimeProvider>();
        s.AddSingleton<TimeProvider>(clock);
    });

    private async Task<HttpStatusCode> Status(HttpClient c, string url) { using var r = await c.GetAsync(url); return r.StatusCode; }

    [Fact]
    public async Task A_burst_of_file_requests_reads_the_database_once_and_not_for_every_file()
    {
        var counter = new CommandCounter();
        var apps = GrantHost(counter, new MovableClock());
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var root = frame[..(frame.LastIndexOf("/app/", StringComparison.Ordinal) + 1)];

        Assert.Equal(HttpStatusCode.OK, await Status(admin, root + "app/module.wasm"));     // the first one checks everything and is remembered
        var cache = _factory!.Services.GetRequiredService<LaunchGrantCache>();
        Assert.Equal(1, cache.Count);
        var before = counter.Count;

        for (var i = 0; i < 20; i++) Assert.Equal(HttpStatusCode.OK, await Status(admin, i % 2 == 0 ? root + "app/module.wasm" : root + "app/NOTICES.txt"));

        Assert.Equal(before, counter.Count);                                                // twenty files, no database command
    }

    [Fact]
    public async Task Ending_the_session_stops_the_files_on_the_very_next_request_even_while_the_grant_is_remembered()
    {
        var counter = new CommandCounter();
        var apps = GrantHost(counter, new MovableClock());
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        var session = await OpenAppAsync(admin, id);
        var file = (await FrameUrlAsync(admin, session))[..^"index.html".Length] + "module.wasm";
        Assert.Equal(HttpStatusCode.OK, await Status(admin, file));
        var before = counter.Count;
        Assert.Equal(HttpStatusCode.OK, await Status(admin, file));
        Assert.Equal(before, counter.Count);                                                // it is being served from what was remembered

        await SubmitAsync(admin, "/", $"/?handler=End&sessionId={session}");

        Assert.Equal(HttpStatusCode.NotFound, await Status(admin, file));
    }

    [Fact]
    public async Task Revoking_a_statement_stops_the_files_on_the_very_next_request_even_while_the_grant_is_remembered()
    {
        var counter = new CommandCounter();
        var apps = GrantHost(counter, new MovableClock());
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        await StateAsync(member, id);
        var file = (await FrameUrlAsync(member, await OpenAppAsync(member, id)))[..^"index.html".Length] + "module.wasm";
        Assert.Equal(HttpStatusCode.OK, await Status(member, file));
        var before = counter.Count;
        Assert.Equal(HttpStatusCode.OK, await Status(member, file));
        Assert.Equal(before, counter.Count);

        var friendId = await UserIdAsync("friend");
        var statementId = (await StatementsAsync()).Single(s => s.UserId == friendId).Id;
        await SubmitAsync(admin, $"/Admin/Library/Statements?id={id}", $"/Admin/Library/Statements?id={id}&handler=Revoke&statementId={statementId}");

        Assert.Equal(HttpStatusCode.NotFound, await Status(member, file));
    }

    [Fact]
    public async Task Opening_another_app_ends_the_first_and_its_files_stop_at_once()
    {
        var counter = new CommandCounter();
        var apps = GrantHost(counter, new MovableClock());
        var admin = await SetUpAdminAsync();
        var first = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        var second = await AddBundleAppAsync(admin, "Hollow", WriteBigBundle(Path.Combine(apps, "Hollow Bundle")));
        var file = (await FrameUrlAsync(admin, await OpenAppAsync(admin, first)))[..^"index.html".Length] + "module.wasm";
        Assert.Equal(HttpStatusCode.OK, await Status(admin, file));
        Assert.Equal(HttpStatusCode.OK, await Status(admin, file));

        await OpenAppAsync(admin, second);                                                  // one app at a time: this ends the first session

        Assert.Equal(HttpStatusCode.NotFound, await Status(admin, file));
    }

    [Fact]
    public async Task Removing_the_app_or_the_person_stops_the_files_on_the_very_next_request()
    {
        var counter = new CommandCounter();
        var apps = GrantHost(counter, new MovableClock());
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);
        var one = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        var two = await AddBundleAppAsync(admin, "Hollow", WriteBigBundle(Path.Combine(apps, "Hollow Bundle")));
        await StateAsync(member, one);
                var theirs = (await FrameUrlAsync(member, await OpenAppAsync(member, one)))[..^"index.html".Length] + "module.wasm";
        var mine = (await FrameUrlAsync(admin, await OpenAppAsync(admin, two)))[..^"index.html".Length] + "module.wasm";
        foreach (var f in new[] { theirs, mine, theirs, mine }) Assert.Equal(HttpStatusCode.OK, await Status(admin, f));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{await UserIdAsync("friend")}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await Status(admin, theirs));                 // the person is gone
        Assert.Equal(HttpStatusCode.OK, await Status(admin, mine));                         // someone else's files are not disturbed

        await SubmitAsync(admin, "/Admin/Library", $"/Admin/Library?handler=Remove&id={two}");
        Assert.Equal(HttpStatusCode.NotFound, await Status(admin, mine));                   // the app is gone
    }

    [Fact]
    public async Task A_remembered_grant_is_checked_again_after_its_lifetime()
    {
        var counter = new CommandCounter();
        var clock = new MovableClock();
        var apps = GrantHost(counter, clock);
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        var file = (await FrameUrlAsync(admin, await OpenAppAsync(admin, id)))[..^"index.html".Length] + "module.wasm";
        Assert.Equal(HttpStatusCode.OK, await Status(admin, file));
        var before = counter.Count;
        Assert.Equal(HttpStatusCode.OK, await Status(admin, file));
        Assert.Equal(before, counter.Count);

        clock.Ahead = LaunchGrantCache.Lifetime + TimeSpan.FromSeconds(1);

        Assert.Equal(HttpStatusCode.OK, await Status(admin, file));
        Assert.True(counter.Count > before, "after its lifetime the checks should run again");
        var asked = counter.Count;
        Assert.Equal(HttpStatusCode.OK, await Status(admin, file));
        Assert.Equal(asked, counter.Count);                                                 // and the new grant is remembered in turn
    }

    [Fact]
    public async Task Made_up_and_damaged_tokens_are_never_remembered_and_cost_no_database_read()
    {
        var counter = new CommandCounter();
        var apps = GrantHost(counter, new MovableClock());
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var good = frame[..^"index.html".Length] + "module.wasm";
        var cache = _factory!.Services.GetRequiredService<LaunchGrantCache>();
        var before = counter.Count;

        for (var i = 0; i < 100; i++) Assert.Equal(HttpStatusCode.NotFound, await Status(admin, $"http://127.0.0.1/t/not-a-token-{i}/app/module.wasm"));
        Assert.Equal(HttpStatusCode.NotFound, await Status(admin, good.Replace("/t/", "/t/x")));

        Assert.Equal(0, cache.Count);
        Assert.Equal(before, counter.Count);
    }

    [Fact]
    public async Task A_file_that_disappears_while_its_grant_is_remembered_answers_404_and_not_an_error()
    {
        var counter = new CommandCounter();
        var apps = GrantHost(counter, new MovableClock());
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        var id = await AddBundleAppAsync(admin, "Pixel", folder);
        var root = (await FrameUrlAsync(admin, await OpenAppAsync(admin, id)));
        root = root[..(root.LastIndexOf("/app/", StringComparison.Ordinal) + 1)];
        Assert.Equal(HttpStatusCode.OK, await Status(admin, root + "app/module.wasm"));
        Assert.Equal(HttpStatusCode.OK, await Status(admin, root + "app/module.wasm"));       // where it is, its size and its time are now remembered

        File.Delete(Path.Combine(folder, "app", "module.wasm"));

        Assert.Equal(HttpStatusCode.NotFound, await Status(admin, root + "app/module.wasm"));  // not a 500 from a file that is no longer there
        Assert.Equal(HttpStatusCode.OK, await Status(admin, root + "app/NOTICES.txt"));        // and the other files are untouched
    }

    [Fact]
    public async Task Files_the_build_does_not_list_stay_refused_however_many_others_are_remembered()
    {
        var counter = new CommandCounter();
        var apps = GrantHost(counter, new MovableClock());
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        var id = await AddBundleAppAsync(admin, "Pixel", folder);
        var root = (await FrameUrlAsync(admin, await OpenAppAsync(admin, id)));
        root = root[..(root.LastIndexOf("/app/", StringComparison.Ordinal) + 1)];
        File.WriteAllText(Path.Combine(folder, "app", "unlisted.txt"), "not part of the approved build");
        File.WriteAllText(Path.Combine(folder, "app", ".hidden"), "hidden");
        Assert.Equal(HttpStatusCode.OK, await Status(admin, root + "app/module.wasm"));
        Assert.Equal(HttpStatusCode.OK, await Status(admin, root + "app/module.wasm"));

        foreach (var name in new[] { "app/unlisted.txt", "app/.hidden", "build.json", "app/../build.json", "app/module.wasm/", "app%5Cmodule.wasm", "APP/MODULE.WASM" })
            Assert.Equal(HttpStatusCode.NotFound, await Status(admin, root + name));
    }

    [Fact]
    public async Task A_remembered_grant_is_not_shared_with_the_portals_own_address()
    {
        var counter = new CommandCounter();
        var apps = GrantHost(counter, new MovableClock());
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        var file = (await FrameUrlAsync(admin, await OpenAppAsync(admin, id)))[..^"index.html".Length] + "module.wasm";
        Assert.Equal(HttpStatusCode.OK, await Status(admin, file));
        Assert.Equal(HttpStatusCode.OK, await Status(admin, file));

        Assert.Equal(HttpStatusCode.NotFound, await Status(admin, file.Replace("http://127.0.0.1", "http://localhost")));   // the portal's own host never serves an app
    }
}
