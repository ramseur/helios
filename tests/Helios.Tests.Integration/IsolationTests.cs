// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Helios.Data;
using Helios.Host;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>
/// Proves that signed-in users are separate people: their own session, their own identity, and roles taken
/// from the database on every request rather than trusted from the cookie.
/// </summary>
public sealed class IsolationTests : IDisposable
{
    private const string AdminPassword = "admin-test-password-1";
    private const string StarterPassword = "friend-starter-pass-1";
    private const string OwnPassword = "friend-chosen-pass-22";

    private readonly string _dir = Directory.CreateTempSubdirectory("helios-iso-").FullName;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly List<HttpClient> _clients = [];

    public IsolationTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("Helios:DatabasePath", Path.Combine(_dir, "helios.db")));
    }

    public void Dispose()
    {
        foreach (var c in _clients) c.Dispose();
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private HttpClient NewClient(bool handleCookies = true)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = handleCookies });
        _clients.Add(client);
        return client;
    }

    /// <summary>The value a response sets for a cookie (the first part of its Set-Cookie line).</summary>
    private static string CookieFrom(HttpResponseMessage response, string name)
    {
        var line = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(name + "=", StringComparison.Ordinal));
        return line[(name.Length + 1)..line.IndexOf(';')];
    }

    private async Task<HttpStatusCode> MeWith(string cookies)
    {
        var manual = NewClient(handleCookies: false);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        if (cookies.Length > 0) request.Headers.Add("Cookie", cookies);
        return (await manual.SendAsync(request)).StatusCode;
    }

    private async Task<HttpClient> AdminAsync()
    {
        var admin = NewClient();
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/setup",
            new { userName = "admin", password = AdminPassword, acceptTerms = true })).StatusCode);
        return admin;
    }

    /// <summary>Creates a friend, signs them in, and completes their first-sign-in steps so they are a full member.</summary>
    private async Task<HttpClient> MemberAsync(HttpClient admin, string userName = "friend")
    {
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/users", new { userName, password = StarterPassword })).StatusCode);
        var friend = NewClient();
        Assert.Equal(HttpStatusCode.OK, (await friend.PostAsJsonAsync("/api/auth/login", new { userName, password = StarterPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await friend.PostAsJsonAsync("/api/auth/accept-terms", new { accept = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await friend.PostAsJsonAsync("/api/auth/password", new { newPassword = OwnPassword })).StatusCode);
        return friend;
    }

    private async Task SetAdminFlagAsync(string userName, bool isAdmin)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
        await db.Users.Where(u => u.UserName == userName).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsAdmin, isAdmin));
        // A bulk update goes round the hook that forgets what is remembered about people for a few seconds (Helios itself saves role changes through the database context, which does
        // not), so this edit made behind Helios's back says so: the point of the test is that the role is read from the database and not from the cookie.
        _factory.Services.GetRequiredService<Helios.Host.Auth.UserSnapshotCache>().Invalidate();
    }

    private static async Task<JsonElement> Me(HttpClient c) => await c.GetFromJsonAsync<JsonElement>("/api/auth/me");

    [Fact]
    public async Task Two_people_signed_in_at_once_each_get_only_their_own_identity_and_permissions()
    {
        var admin = await AdminAsync();
        var friend = await MemberAsync(admin);

        // Interleave many simultaneous requests from both people.
        var checks = Enumerable.Range(0, 20).SelectMany(_ => new[]
        {
            Task.Run(async () =>
            {
                var me = await Me(admin);
                Assert.Equal("admin", me.GetProperty("userName").GetString());
                Assert.True(me.GetProperty("isAdmin").GetBoolean());
                Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/users")).StatusCode);
            }),
            Task.Run(async () =>
            {
                var me = await Me(friend);
                Assert.Equal("friend", me.GetProperty("userName").GetString());
                Assert.False(me.GetProperty("isAdmin").GetBoolean());
                Assert.Equal(HttpStatusCode.Forbidden, (await friend.GetAsync("/api/users")).StatusCode);
            }),
        });

        await Task.WhenAll(checks);
    }

    [Fact]
    public async Task Session_signing_keys_are_stored_in_the_data_folder_so_sessions_survive_a_restart()
    {
        var admin = await AdminAsync();
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/auth/me")).StatusCode);

        var keys = Path.Combine(_dir, "keys");
        Assert.True(Directory.Exists(keys));
        Assert.NotEmpty(Directory.GetFiles(keys, "*.xml"));

        // A host started on the same data folder after the first one stopped accepts the first host's cookie.
        var login = await NewClient().PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = AdminPassword });
        var cookie = $"helios.session={CookieFrom(login, "helios.session")}; helios.browser={CookieFrom(login, "helios.browser")}";
        _factory.Dispose(); // a restart: the first copy stops and frees the data folder
        SqliteConnection.ClearAllPools();

        using var restarted = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("Helios:DatabasePath", Path.Combine(_dir, "helios.db")));
        using var client = restarted.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        request.Headers.Add("Cookie", cookie);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task A_second_copy_started_on_a_data_folder_that_is_in_use_is_refused()
    {
        await AdminAsync(); // the first copy is running on the folder

        using var second = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("Helios:DatabasePath", Path.Combine(_dir, "helios.db")));

        // Program returns before the host exists, so the test server cannot be built; the real program prints why and exits.
        Assert.ThrowsAny<Exception>(() => second.CreateClient());
        Assert.Throws<DataFolderException>(() => DataFolderGuard.Acquire(_dir, attempts: 1, pause: TimeSpan.Zero));
    }

    [Fact]
    public async Task One_person_signing_out_does_not_affect_anyone_else()
    {
        var admin = await AdminAsync();
        var friend = await MemberAsync(admin);

        await friend.PostAsJsonAsync("/api/auth/logout", new { });

        Assert.Equal(HttpStatusCode.Unauthorized, (await friend.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task A_session_cookie_cannot_be_forged_or_altered()
    {
        var admin = await AdminAsync();
        var friend = await MemberAsync(admin);

        // Take friend's real cookie, then try variations of it with a client that sends cookies by hand.
        var login = await NewClient().PostAsJsonAsync("/api/auth/login", new { userName = "friend", password = OwnPassword });
        var value = CookieFrom(login, "helios.session");
        var browser = CookieFrom(login, "helios.browser");
        Task<HttpStatusCode> StatusWith(string cookieValue) => MeWith($"helios.session={cookieValue}; helios.browser={browser}");

        Assert.Equal(HttpStatusCode.OK, await StatusWith(value)); // the genuine cookie works
        var middle = value.Length / 2;
        var flipped = value[..middle] + (value[middle] == 'A' ? 'B' : 'A') + value[(middle + 1)..];
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusWith(flipped));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusWith(value[..^8]));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusWith("admin"));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusWith(""));
    }

    [Fact]
    public async Task A_sign_in_works_only_with_the_browser_cookie_it_was_made_with_so_a_planted_one_is_refused()
    {
        var admin = await AdminAsync();
        await MemberAsync(admin);

        // The friend signs in; this is the pair an app on a neighbouring port could try to write into someone else's browser.
        var login = await NewClient(handleCookies: false).PostAsJsonAsync("/api/auth/login", new { userName = "friend", password = OwnPassword });
        var session = CookieFrom(login, "helios.session");
        var browser = CookieFrom(login, "helios.browser");
        Assert.Contains("httponly", login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("helios.browser=", StringComparison.Ordinal)), StringComparison.OrdinalIgnoreCase);

        // Someone else's browser, which has visited Helios and so has its own browser cookie (a script can't overwrite it: it is HttpOnly).
        var other = await NewClient(handleCookies: false).GetAsync("/Login");
        var theirs = CookieFrom(other, "helios.browser");
        Assert.NotEqual(browser, theirs);

        Assert.Equal(HttpStatusCode.OK, await MeWith($"helios.session={session}; helios.browser={browser}"));        // where it was made
        Assert.Equal(HttpStatusCode.Unauthorized, await MeWith($"helios.session={session}; helios.browser={theirs}")); // planted in another browser
        Assert.Equal(HttpStatusCode.Unauthorized, await MeWith($"helios.session={session}"));                          // with no browser cookie
        Assert.Equal(HttpStatusCode.Unauthorized, await MeWith($"helios.session={session}; helios.browser=short"));    // with a made-up one
    }

    [Fact]
    public async Task Roles_come_from_the_database_on_every_request_not_from_the_cookie()
    {
        var admin = await AdminAsync();
        var friend = await MemberAsync(admin);
        Assert.Equal(HttpStatusCode.Forbidden, (await friend.GetAsync("/api/users")).StatusCode);

        await SetAdminFlagAsync("friend", true); // promoted: takes effect on the very next request
        Assert.Equal(HttpStatusCode.OK, (await friend.GetAsync("/api/users")).StatusCode);

        await SetAdminFlagAsync("friend", false); // demoted: same session is refused again
        Assert.Equal(HttpStatusCode.Forbidden, (await friend.GetAsync("/api/users")).StatusCode);

        await SetAdminFlagAsync("admin", false); // even the original admin loses access without signing out
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/users")).StatusCode);
    }

    [Fact]
    public async Task A_removed_users_old_session_does_not_work_for_a_new_account_with_the_same_name()
    {
        var admin = await AdminAsync();
        var oldFriend = await MemberAsync(admin);
        var users = await admin.GetFromJsonAsync<JsonElement>("/api/users");
        var friendId = users.EnumerateArray().Single(u => u.GetProperty("userName").GetString() == "friend").GetProperty("id").GetInt32();
        await admin.DeleteAsync($"/api/users/{friendId}");

        var newFriend = await MemberAsync(admin); // same user name, brand-new account

        Assert.Equal(HttpStatusCode.Unauthorized, (await oldFriend.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await newFriend.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Users_cannot_act_on_other_users_accounts_through_the_password_or_terms_endpoints()
    {
        var admin = await AdminAsync();
        var friend = await MemberAsync(admin);

        // These endpoints take no user id: they only ever act on the signed-in person.
        await friend.PostAsJsonAsync("/api/auth/password", new { newPassword = "friend-changed-pass-33", currentPassword = OwnPassword });

        Assert.Equal(HttpStatusCode.OK, (await NewClient().PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = AdminPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await NewClient().PostAsJsonAsync("/api/auth/login", new { userName = "friend", password = OwnPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await NewClient().PostAsJsonAsync("/api/auth/login", new { userName = "friend", password = "friend-changed-pass-33" })).StatusCode);
    }
}
