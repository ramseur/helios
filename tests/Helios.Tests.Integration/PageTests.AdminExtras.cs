// SPDX-License-Identifier: BUSL-1.1
using System.IO.Compression;
using System.Net;
using Helios.Data;
using Helios.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>Promoting and demoting admins, signing people out everywhere, and the data backup.</summary>
public sealed partial class PageTests
{
    private async Task<int> UserIdAsync(string userName)
    {
        using var scope = _factory!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
        return await db.Users.Where(u => u.UserName == userName).Select(u => u.Id).SingleAsync();
    }

    [Fact]
    public async Task An_admin_can_promote_and_demote_and_it_applies_at_once_but_not_to_themselves()
    {
        var admin = await SetUpAdminAsync();
        var friend = await AddMemberAsync(admin);
        var friendId = await UserIdAsync("friend");
        Assert.DoesNotContain("href=\"/Admin\"", await GetAsync(friend, "/")); // a member has no Admin menu

        var promote = await SubmitAsync(admin, "/Admin/Users", $"/Admin/Users?handler=Role&id={friendId}&admin=true");
        Assert.Equal(HttpStatusCode.Redirect, promote.StatusCode);
        Assert.Contains("href=\"/Admin\"", await GetAsync(friend, "/")); // no new sign-in needed
        Assert.Equal(HttpStatusCode.OK, (await friend.GetAsync("/Admin/Users")).StatusCode);

        await SubmitAsync(admin, "/Admin/Users", $"/Admin/Users?handler=Role&id={friendId}&admin=false");
        Assert.DoesNotContain("href=\"/Admin\"", await GetAsync(friend, "/"));
        Assert.Contains("/AccessDenied", Location(await friend.GetAsync("/Admin/Users")));

        // Nobody changes their own role, so there is always an admin.
        var adminId = await UserIdAsync("admin");
        await SubmitAsync(admin, "/Admin/Users", $"/Admin/Users?handler=Role&id={adminId}&admin=false");
        Assert.Contains("You can&#x27;t change your own role", await GetAsync(admin, "/Admin/Users"));
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/Admin/Users")).StatusCode);
    }

    [Fact]
    public async Task An_admin_chooses_the_role_when_adding_a_user_and_any_number_of_admins_can_manage_people()
    {
        var admin = await SetUpAdminAsync();
        Assert.Contains("name=\"Input.Role\"", await GetAsync(admin, "/Admin/Users"));   // the Add dialog asks for a role

        // A second admin, a plain member (no role sent), and a role that is not "admin" (treated as a member, never as an admin).
        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(admin, "/Admin/Users", "/Admin/Users?handler=Add", ("Input.UserName", "second"), ("Input.Password", StarterPassword), ("Input.Role", "admin"))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(admin, "/Admin/Users", "/Admin/Users?handler=Add", ("Input.UserName", "plain"), ("Input.Password", StarterPassword))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(admin, "/Admin/Users", "/Admin/Users?handler=Add", ("Input.UserName", "sneaky"), ("Input.Password", StarterPassword), ("Input.Role", "root"))).StatusCode);

        async Task<HttpClient> SignInAsync(string name)
        {
            var client = Browser();
            Assert.Equal(HttpStatusCode.Redirect, (await LoginAsync(client, name, StarterPassword)).StatusCode);
            Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(client, "/Account/Terms", "/Account/Terms", ("Accept", "true"))).StatusCode);
            Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(client, "/Account/Password", "/Account/Password", ("Input.NewPassword", OwnPassword), ("Input.ConfirmPassword", OwnPassword))).StatusCode);
            return client;
        }

        var second = await SignInAsync("second");
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/Admin/Users")).StatusCode);          // an admin from the start
        Assert.Contains("href=\"/Admin\"", await GetAsync(second, "/"));
        Assert.Contains("/AccessDenied", Location(await (await SignInAsync("plain")).GetAsync("/Admin/Users")));
        Assert.Contains("/AccessDenied", Location(await (await SignInAsync("sneaky")).GetAsync("/Admin/Users")));

        var entries = await AuditEntriesAsync();
        Assert.Contains("second (admin)", entries.Single(e => e.Action == "Added a user" && (e.Details ?? "").StartsWith("second")).Details);
        Assert.Contains("plain (member)", entries.Single(e => e.Action == "Added a user" && (e.Details ?? "").StartsWith("plain")).Details);

        // The second admin can change roles too, including the first admin's; one admin is always left because nobody changes their own role.
        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(second, "/Admin/Users", $"/Admin/Users?handler=Role&id={await UserIdAsync("admin")}&admin=false")).StatusCode);
        Assert.Contains("/AccessDenied", Location(await admin.GetAsync("/Admin/Users")));
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/Admin/Users")).StatusCode);
    }

    [Fact]
    public async Task A_member_cannot_change_roles_or_sign_others_out()
    {
        var admin = await SetUpAdminAsync();
        var friend = await AddMemberAsync(admin);
        var adminId = await UserIdAsync("admin");

        foreach (var url in new[] { $"/Admin/Users?handler=Role&id={adminId}&admin=false", $"/Admin/Users?handler=SignOut&id={adminId}" })
        {
            var attempt = await SubmitAsync(friend, "/Account/Settings", url);
            Assert.Contains("/AccessDenied", Location(attempt));
        }

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/Admin/Users")).StatusCode); // still an admin, still signed in
    }

    [Fact]
    public async Task Sign_out_everywhere_ends_every_session_of_that_person_on_every_device()
    {
        var admin = await SetUpAdminAsync();
        var phone = await AddMemberAsync(admin);
        var laptop = Browser();
        Assert.Equal(HttpStatusCode.Redirect, (await LoginAsync(laptop, "friend", OwnPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await laptop.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync("/")).StatusCode);

        var out1 = await SubmitAsync(phone, "/Account/Settings", "/Account/Settings?handler=SignOutEverywhere");
        Assert.Equal(HttpStatusCode.Redirect, out1.StatusCode);
        Assert.Contains("/Login", Location(out1));
        Assert.Contains("/Login", Location(await phone.GetAsync("/")));
        Assert.Contains("/Login", Location(await laptop.GetAsync("/"))); // the other device is signed out too

        // They can sign in again with their own password.
        Assert.Equal(HttpStatusCode.Redirect, (await LoginAsync(laptop, "friend", OwnPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await laptop.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task An_admin_can_sign_a_person_out_everywhere_without_touching_other_people()
    {
        var admin = await SetUpAdminAsync();
        var friend = await AddMemberAsync(admin);
        var friendId = await UserIdAsync("friend");

        await SubmitAsync(admin, "/Admin/Users", $"/Admin/Users?handler=SignOut&id={friendId}");
        Assert.Contains("/Login", Location(await friend.GetAsync("/")));
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/Admin/Users")).StatusCode);
    }

    [Fact]
    public async Task The_backup_is_a_zip_with_a_working_copy_of_the_database_and_nothing_secret_besides_it()
    {
        var admin = await SetUpAdminAsync();
        await AddMemberAsync(admin);

        var overview = await GetAsync(admin, "/Admin");
        Assert.Contains("Download a backup", overview);

        var response = await SubmitAsync(admin, "/Admin", "/Admin/Backup");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("helios-backup-", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
        Assert.Equal(["README.txt", "helios.db"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ToArray()); // no keys, no emulators, no logs

        var dbFile = Path.Combine(_dir, "restored.db");
        await using (var entry = zip.GetEntry("helios.db")!.Open())
        await using (var file = File.Create(dbFile)) await entry.CopyToAsync(file);
        Assert.Equal("SQLite format 3\0", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(dbFile)[..16]));

        // The copy holds the accounts, so it can be restored.
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbFile};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Users";
        Assert.Equal(2L, (long)(await command.ExecuteScalarAsync())!);

        using var readme = new StreamReader(zip.GetEntry("README.txt")!.Open());
        var text = await readme.ReadToEndAsync();
        Assert.Contains("To restore", text);
        Assert.Contains("hashed passwords", text);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "data"), "backup-*.tmp")); // the temporary copy is cleaned up
    }

    [Fact]
    public async Task Only_admins_can_download_a_backup()
    {
        var admin = await SetUpAdminAsync();
        var friend = await AddMemberAsync(admin);

        var attempt = await SubmitAsync(friend, "/Account/Settings", "/Admin/Backup");
        Assert.Contains("/AccessDenied", Location(attempt));
        Assert.Contains("/Login", Location(await Browser().GetAsync("/Admin/Backup")));
    }
}
