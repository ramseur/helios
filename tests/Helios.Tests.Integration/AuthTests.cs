// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Helios.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>Sign-in, sessions, roles, and the legal-acceptance gate, against the real host and a throwaway database.</summary>
public sealed class AuthTests : IDisposable
{
    private const string AdminPassword = "admin-test-password-1";
    private const string StarterPassword = "friend-starter-pass-1";
    private const string OwnPassword = "friend-chosen-pass-22";

    private readonly string _dir = Directory.CreateTempSubdirectory("helios-auth-").FullName;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly List<HttpClient> _clients = [];

    public AuthTests()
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

    private HttpClient NewClient()
    {
        var client = _factory.CreateClient(); // each client has its own cookie jar, like a separate browser
        _clients.Add(client);
        return client;
    }

    private static Task<HttpResponseMessage> Post(HttpClient c, string url, object body) => c.PostAsJsonAsync(url, body);

    /// <summary>Completes first-run setup. The admin's client comes back already signed in.</summary>
    private async Task<HttpClient> SetupAdminAsync()
    {
        var admin = NewClient();
        var response = await Post(admin, "/api/setup", new { userName = "admin", password = AdminPassword, acceptTerms = true });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return admin;
    }

    private async Task<HttpClient> LoginAsync(string userName, string password)
    {
        var client = NewClient();
        var response = await Post(client, "/api/auth/login", new { userName, password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    /// <summary>Admin adds a friend with a starter password; the friend signs in and is returned.</summary>
    private async Task<(HttpClient Admin, HttpClient Friend)> AdminAndNewFriendAsync()
    {
        var admin = await SetupAdminAsync();
        var created = await Post(admin, "/api/users", new { userName = "friend", password = StarterPassword });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (admin, await LoginAsync("friend", StarterPassword));
    }

    [Fact]
    public async Task An_admin_can_create_another_admin_through_the_api_and_a_user_is_a_member_unless_asked()
    {
        var admin = await SetupAdminAsync();
        var second = await Post(admin, "/api/users", new { userName = "second", password = StarterPassword, isAdmin = true });
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.True((await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isAdmin").GetBoolean());
        var plain = await Post(admin, "/api/users", new { userName = "plain", password = StarterPassword });
        Assert.False((await plain.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isAdmin").GetBoolean());

        var secondClient = await LoginAsync("second", StarterPassword);
        await MakeFriendAMemberAsync(secondClient);
        Assert.Equal(HttpStatusCode.OK, (await secondClient.GetAsync("/api/users")).StatusCode);   // an admin
        var plainClient = await LoginAsync("plain", StarterPassword);
        await MakeFriendAMemberAsync(plainClient);
        Assert.Equal(HttpStatusCode.Forbidden, (await plainClient.GetAsync("/api/users")).StatusCode);
    }

    private async Task MakeFriendAMemberAsync(HttpClient friend)
    {
        Assert.Equal(HttpStatusCode.NoContent, (await Post(friend, "/api/auth/accept-terms", new { accept = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(friend, "/api/auth/password", new { newPassword = OwnPassword })).StatusCode);
    }

    [Fact]
    public async Task Wrong_password_and_unknown_user_get_the_same_answer()
    {
        await SetupAdminAsync();
        var client = NewClient();

        var wrongPassword = await Post(client, "/api/auth/login", new { userName = "admin", password = "not-the-password-123" });
        var unknownUser = await Post(client, "/api/auth/login", new { userName = "nobody", password = "not-the-password-123" });

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownUser.StatusCode);
        Assert.Equal(await wrongPassword.Content.ReadAsStringAsync(), await unknownUser.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Login_sets_an_httponly_samesite_strict_session_cookie()
    {
        await SetupAdminAsync();

        var response = await Post(NewClient(), "/api/auth/login", new { userName = "ADMIN", password = AdminPassword }); // user names ignore case

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("helios.session=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Anonymous_requests_to_protected_endpoints_get_401()
    {
        await SetupAdminAsync();
        var anonymous = NewClient();

        foreach (var url in new[] { "/api/auth/me", "/api/providers", "/api/users" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task Setup_signs_the_new_admin_in()
    {
        var admin = await SetupAdminAsync();

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/providers")).StatusCode);
        var me = await admin.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.True(me.GetProperty("isAdmin").GetBoolean());
    }

    [Fact]
    public async Task A_new_user_must_accept_the_terms_and_pick_a_password_before_using_the_app()
    {
        var (_, friend) = await AdminAndNewFriendAsync();

        var me = await friend.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.False(me.GetProperty("termsAccepted").GetBoolean());
        Assert.True(me.GetProperty("mustChangePassword").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await friend.GetAsync("/api/providers")).StatusCode);

        await MakeFriendAMemberAsync(friend);

        Assert.Equal(HttpStatusCode.OK, (await friend.GetAsync("/api/providers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await friend.GetAsync("/api/users")).StatusCode); // member, not admin
    }

    [Fact]
    public async Task Accepting_terms_requires_an_explicit_yes()
    {
        var (_, friend) = await AdminAndNewFriendAsync();

        var response = await Post(friend, "/api/auth/accept-terms", new { accept = false });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Changing_password_signs_out_the_users_other_sessions_but_not_this_one()
    {
        var (_, friend) = await AdminAndNewFriendAsync();
        var otherDevice = await LoginAsync("friend", StarterPassword);
        Assert.Equal(HttpStatusCode.OK, (await otherDevice.GetAsync("/api/auth/me")).StatusCode);

        await MakeFriendAMemberAsync(friend);

        Assert.Equal(HttpStatusCode.OK, (await friend.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await otherDevice.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(NewClient(), "/api/auth/login", new { userName = "friend", password = StarterPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Post(NewClient(), "/api/auth/login", new { userName = "friend", password = OwnPassword })).StatusCode);
    }

    [Fact]
    public async Task A_later_password_change_needs_the_current_password_so_a_stolen_session_cannot_take_the_account()
    {
        var (_, friend) = await AdminAndNewFriendAsync();
        await MakeFriendAMemberAsync(friend); // the first change, from the starter password, asked for nothing more

        const string newer = "a-newer-password-8842";
        var none = await Post(friend, "/api/auth/password", new { newPassword = newer });
        var wrong = await Post(friend, "/api/auth/password", new { newPassword = newer, currentPassword = "not-the-current-password" });
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Contains("current password", await wrong.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await NewClient().PostAsJsonAsync("/api/auth/login", new { userName = "friend", password = OwnPassword })).StatusCode); // nothing changed

        Assert.Equal(HttpStatusCode.NoContent, (await Post(friend, "/api/auth/password", new { newPassword = newer, currentPassword = OwnPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await NewClient().PostAsJsonAsync("/api/auth/login", new { userName = "friend", password = newer })).StatusCode);
    }

    [Fact]
    public async Task Password_change_needs_a_strong_new_password_but_not_the_old_one()
    {
        var (_, friend) = await AdminAndNewFriendAsync();

        var tooShort = await Post(friend, "/api/auth/password", new { newPassword = "short" });
        var unchanged = await Post(friend, "/api/auth/password", new { newPassword = StarterPassword });

        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unchanged.StatusCode);
    }

    [Fact]
    public async Task Logout_ends_the_session()
    {
        var admin = await SetupAdminAsync();

        Assert.Equal(HttpStatusCode.NoContent, (await Post(admin, "/api/auth/logout", new { })).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Repeated_login_attempts_are_rate_limited()
    {
        await SetupAdminAsync(); // setup used one attempt from the same address
        var client = NewClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 12; i++)
            statuses.Add((await Post(client, "/api/auth/login", new { userName = "admin", password = "wrong-password-123" })).StatusCode);

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        Assert.Equal(HttpStatusCode.Unauthorized, statuses[0]);
    }

    [Fact]
    public async Task The_sign_in_limit_can_be_raised_for_a_host_where_many_people_share_one_address()
    {
        using var factory = _factory.WithWebHostBuilder(b => b.UseSetting("Helios:SignInsPerMinute", "30"));
        using var client = factory.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 25; i++)
            statuses.Add((await Post(client, "/api/auth/login", new { userName = "nobody", password = "wrong-password-123" })).StatusCode);

        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, statuses);   // the default of 10 would have refused from the eleventh
    }

    [Fact]
    public async Task A_new_legal_version_locks_a_member_out_until_they_accept_it_again()
    {
        var (_, friend) = await AdminAndNewFriendAsync();
        await MakeFriendAMemberAsync(friend);
        Assert.Equal(HttpStatusCode.OK, (await friend.GetAsync("/api/providers")).StatusCode);

        // Simulate LEGAL.md having changed since this user last accepted it.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
            await db.TermsAcceptances.ExecuteUpdateAsync(s => s.SetProperty(t => t.LegalVersion, "older-version"));
            _factory.Services.GetRequiredService<Helios.Host.Auth.UserSnapshotCache>().Invalidate();   // a bulk edit made behind Helios's back, which the save hook cannot see
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await friend.GetAsync("/api/providers")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(friend, "/api/auth/accept-terms", new { accept = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await friend.GetAsync("/api/providers")).StatusCode);
    }

    [Fact]
    public async Task Admin_can_list_and_remove_users_and_a_removed_user_is_signed_out()
    {
        var (admin, friend) = await AdminAndNewFriendAsync();

        var users = await admin.GetFromJsonAsync<JsonElement>("/api/users");
        Assert.Equal(2, users.GetArrayLength());
        var friendId = users.EnumerateArray().Single(u => u.GetProperty("userName").GetString() == "friend").GetProperty("id").GetInt32();

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{friendId}")).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await friend.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(NewClient(), "/api/auth/login", new { userName = "friend", password = StarterPassword })).StatusCode);
    }

    [Fact]
    public async Task Admin_cannot_remove_themselves_or_create_duplicate_or_weak_accounts()
    {
        var admin = await SetupAdminAsync();
        var me = await admin.GetFromJsonAsync<JsonElement>("/api/users");
        var adminId = me.EnumerateArray().Single().GetProperty("id").GetInt32();

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.DeleteAsync($"/api/users/{adminId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(admin, "/api/users", new { userName = "Admin", password = StarterPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(admin, "/api/users", new { userName = "pal", password = "short" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync("/api/users/9999")).StatusCode);
    }

    [Fact]
    public async Task Stored_password_hashes_are_salted_and_never_contain_the_password()
    {
        var (_, _) = await AdminAndNewFriendAsync();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
        var hashes = await db.Users.Select(u => u.PasswordHash).ToListAsync();

        Assert.Equal(2, hashes.Distinct().Count());
        Assert.DoesNotContain(hashes, h => h.Contains(AdminPassword) || h.Contains(StarterPassword));
    }
}
