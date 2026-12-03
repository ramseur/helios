// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Http.Json;
using Helios.Host.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>The owner's codes: the setup code at first run, and the recovery code that only <c>--recover</c> makes.</summary>
public sealed partial class PageTests
{
    private const string NewPassword = "a-brand-new-password-9";

    private string SetupCodeFile => Path.Combine(_dir, "data", "setup-code.txt");
    private string RecoveryCodeFile => Path.Combine(_dir, "data", "recovery-code.txt");

    private HttpClient From(string peer)
    {
        var client = Browser();
        client.DefaultRequestHeaders.Add("X-Test-Peer", peer);
        return client;
    }

    [Fact]
    public async Task First_run_writes_the_setup_code_at_start_and_once_the_admin_exists_no_code_is_left()
    {
        Host();
        var browser = Browser();
        await GetAsync(browser, "/Login", HttpStatusCode.Redirect);   // the host has started, nobody has visited Setup
        Assert.Matches("^([A-Z2-9]{4}-){4}[A-Z2-9]{4}$", File.ReadAllText(SetupCodeFile).Trim());
        Assert.False(File.Exists(RecoveryCodeFile));

        await SetUpAdminAsync();
        Assert.False(File.Exists(SetupCodeFile));
        Assert.False(File.Exists(RecoveryCodeFile));
    }

    [Fact]
    public async Task The_json_setup_call_needs_the_setup_code_from_another_device_just_as_the_page_does()
    {
        Host(configure: s => s.AddTransient<IStartupFilter, PeerFilter>());
        var remote = From("203.0.113.9");
        await GetAsync(remote, "/Login", HttpStatusCode.Redirect);
        var code = File.ReadAllText(SetupCodeFile).Trim();
        JsonContent Body(string? typed) => JsonContent.Create(new { userName = "admin", password = AdminPassword, acceptTerms = true, setupCode = typed });

        Assert.Equal(HttpStatusCode.Forbidden, (await remote.PostAsync("/api/setup", Body(null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await remote.PostAsync("/api/setup", Body("AAAA-AAAA-AAAA-AAAA-AAAA"))).StatusCode);
        Assert.False((await remote.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/setup/status")).GetProperty("setupComplete").GetBoolean());   // nothing was created

        Assert.Equal(HttpStatusCode.Created, (await remote.PostAsync("/api/setup", Body(code))).StatusCode);
        Assert.False(File.Exists(SetupCodeFile));
    }

    private string RecoveryPasswordFile => Path.Combine(_dir, "data", "recovery-password.txt");

    [Fact]
    public async Task Recover_gives_the_admin_a_starter_password_in_a_file_ends_the_old_sessions_and_never_prints_it()
    {
        var factory = Host();
        var admin = await SetUpAdminAsync();
        Assert.False(File.Exists(RecoveryPasswordFile));

        var output = new StringWriter();
        Assert.Equal(0, await AdminRecovery.RunAsync(factory.Services, Path.Combine(_dir, "data"), output));

        var starter = File.ReadAllText(RecoveryPasswordFile).Trim();
        Assert.Matches("^([A-Z2-9]{4}-){4}[A-Z2-9]{4}$", starter);
        Assert.Contains(RecoveryPasswordFile, output.ToString());
        Assert.DoesNotContain(starter, output.ToString());

        var old = await admin.GetAsync("/Admin/Users");                 // the session from before is over
        Assert.Equal(HttpStatusCode.Redirect, old.StatusCode);
        Assert.Contains("/Login", Location(old));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(Browser(), "admin", AdminPassword)).StatusCode);   // the old password no longer works

        var fresh = Browser();
        Assert.Equal(HttpStatusCode.Redirect, (await LoginAsync(fresh, "admin", starter)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await fresh.GetAsync("/Admin/Users")).StatusCode);            // a starter password must be replaced first
    }

    [Fact]
    public async Task Recover_with_no_admin_yet_says_so_and_writes_no_password()
    {
        var factory = Host();
        var output = new StringWriter();
        Assert.Equal(0, await AdminRecovery.RunAsync(factory.Services, Path.Combine(_dir, "data"), output));
        Assert.Contains("nothing to recover", output.ToString());
        Assert.False(File.Exists(RecoveryPasswordFile));
    }

    [Fact]
    public async Task The_starter_password_file_goes_at_the_next_start_once_the_admin_has_chosen_their_own()
    {
        var factory = Host();
        await SetUpAdminAsync();
        await AdminRecovery.RunAsync(factory.Services, Path.Combine(_dir, "data"), TextWriter.Null);
        await AdminRecovery.RemoveSpentFileAsync(factory.Services, Path.Combine(_dir, "data"));
        Assert.True(File.Exists(RecoveryPasswordFile));                  // still the admin's only way in

        var starter = File.ReadAllText(RecoveryPasswordFile).Trim();
        var admin = Browser();
        await LoginAsync(admin, "admin", starter);
        await SubmitAsync(admin, "/Account/Password", "/Account/Password", ("Input.NewPassword", NewPassword), ("Input.ConfirmPassword", NewPassword));
        Assert.Contains("Reset an admin password with --recover", await GetAsync(admin, "/Admin/Audit"));
        await AdminRecovery.RemoveSpentFileAsync(factory.Services, Path.Combine(_dir, "data"));
        Assert.False(File.Exists(RecoveryPasswordFile));
    }

    [Fact]
    public async Task There_is_no_recover_page_at_any_time()
    {
        Host();
        var admin = await SetUpAdminAsync();
        await GetAsync(admin, "/Recover", HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.Redirect, (await Browser().GetAsync("/Recover")).StatusCode);   // signed out: sent to sign in, nothing there to see
    }

    [Fact]
    public void A_code_file_can_be_read_only_by_the_account_running_helios_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Directory.CreateTempSubdirectory("helios-acl-").FullName, "code.txt");
        OneTimeCode.WriteFile(path, "ABCD");
        var rules = new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
        var rule = Assert.Single(rules.Cast<System.Security.AccessControl.FileSystemAccessRule>());
        Assert.Equal(System.Security.Principal.WindowsIdentity.GetCurrent().User, rule.IdentityReference);
        Assert.False(rule.IsInherited);
    }
}
