// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Host.Auth;
using Helios.Host.Network;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Helios.Tests.Integration;

/// <summary>Host names a visit from this PC may use (DNS rebinding) and the one-time setup code for a visit from another device.</summary>
public sealed partial class PageTests
{
    private static readonly IPAddress ThisPc = IPAddress.Loopback;
    private static readonly IPAddress Stranger = IPAddress.Parse("203.0.113.9");

    private static ProxyRange Proxy(string text) { Assert.True(ProxyRange.TryParse(text, out var range)); return range; }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("LOCALHOST", true)]
    [InlineData("app.localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("[::1]", true)]
    [InlineData("evil.example.com", false)]         // a page whose name was pointed at 127.0.0.1
    [InlineData("localhost.evil.example", false)]
    [InlineData("10.0.0.5", false)]
    public void A_visit_from_this_pc_must_use_a_name_for_this_pc(string host, bool allowed) =>
        Assert.Equal(allowed, HostCheckMiddleware.IsAllowed(host, ThisPc, [], null));

    [Fact]
    public void The_check_leaves_other_devices_listed_proxies_and_the_app_host_alone()
    {
        Assert.True(HostCheckMiddleware.IsAllowed("anything.example", Stranger, [], null));   // another device can already reach Helios directly
        Assert.True(HostCheckMiddleware.IsAllowed("anything.example", null, [], null));       // no address at all (in-process)
        Assert.True(HostCheckMiddleware.IsAllowed("apps.home", ThisPc, [], "apps.home:8443"));
        Assert.False(HostCheckMiddleware.IsAllowed("other.home", ThisPc, [], "apps.home:8443"));
        Assert.True(HostCheckMiddleware.IsAllowed("helios.example.com", ThisPc, [Proxy("127.0.0.1")], null)); // a proxy on this PC the admin listed
    }

    [Fact]
    public async Task A_rebound_name_gets_a_400_and_never_reaches_the_page()
    {
        var folder = Directory.CreateTempSubdirectory("helios-hostcheck-").FullName;
        var reached = false;
        var middleware = new HostCheckMiddleware(_ => { reached = true; return Task.CompletedTask; }, new NetworkSettingsStore(folder), new Helios.Host.Library.AppOriginOptions(null));

        var rebound = Visit("127.0.0.1", host: "evil.example.com", path: "/Setup");
        rebound.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(rebound);
        Assert.Equal(400, rebound.Response.StatusCode);
        Assert.False(reached);

        await middleware.InvokeAsync(Visit("127.0.0.1", host: "localhost:5171", path: "/Setup"));
        Assert.True(reached);
    }

    private sealed class PeerFilter : IStartupFilter
    {
        /// <summary>Lets a test say which address a request comes from (the test server has none) with the X-Test-Peer header.</summary>
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue("X-Test-Peer", out var peer)) context.Connection.RemoteIpAddress = IPAddress.Parse(peer.ToString());
                return nextMiddleware();
            });
            next(app);
        };
    }

    [Fact]
    public async Task Setting_up_from_another_device_needs_the_one_time_code()
    {
        Host(configure: s => s.AddTransient<IStartupFilter, PeerFilter>());
        var remote = Browser();
        remote.DefaultRequestHeaders.Add("X-Test-Peer", "203.0.113.9");

        Assert.Contains("Setup code", await GetAsync(remote, "/Setup"));
        var codeFile = Path.Combine(_dir, "data", "setup-code.txt");
        Assert.True(File.Exists(codeFile));
        var code = File.ReadAllText(codeFile).Trim();
        Assert.Matches("^([A-Z2-9]{4}-){4}[A-Z2-9]{4}$", code);   // 20 letters and digits, 100 bits

        (string, string)[] fields(string typed) =>
            [("Input.SetupCode", typed), ("Input.UserName", "admin"), ("Input.Password", AdminPassword), ("Input.ConfirmPassword", AdminPassword), ("Input.AcceptTerms", "true")];

        var wrong = await SubmitAsync(remote, "/Setup", "/Setup", fields("AAAA-AAAA-AAAA-AAAA-AAAA"));
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Contains("That setup code isn&#x27;t right", await wrong.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(remote, "/Setup", "/Setup", fields(""))).StatusCode);

        var right = await SubmitAsync(remote, "/Setup", "/Setup", fields(code.ToLowerInvariant().Replace("-", " ")));   // case, dash and spaces don't matter
        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
        Assert.False(File.Exists(codeFile));   // gone as soon as the admin exists

    }

    [Fact]
    public async Task Setting_up_from_this_pc_needs_the_code_too()
    {
        Host(configure: s => s.AddTransient<IStartupFilter, PeerFilter>());
        var local = Browser();
        local.DefaultRequestHeaders.Add("X-Test-Peer", "127.0.0.1");
        Assert.Contains("Setup code", await GetAsync(local, "/Setup"));
        var codeFile = Path.Combine(_dir, "data", "setup-code.txt");
        var code = File.ReadAllText(codeFile).Trim();

        (string, string)[] fields(string typed) =>
            [("Input.SetupCode", typed), ("Input.UserName", "admin"), ("Input.Password", AdminPassword), ("Input.ConfirmPassword", AdminPassword), ("Input.AcceptTerms", "true")];
        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(local, "/Setup", "/Setup", fields(""))).StatusCode);   // no code, no admin
        Assert.Equal(HttpStatusCode.Redirect, (await SubmitAsync(local, "/Setup", "/Setup", fields(code))).StatusCode);
        Assert.False(File.Exists(codeFile));
    }

    [Fact]
    public async Task The_setup_code_is_in_the_file_and_never_in_the_console_or_the_log()
    {
        var output = new StringWriter();
        var console = Console.Out;
        Console.SetOut(TextWriter.Synchronized(output)); // other tests write to the console at the same time
        string code;
        try
        {
            Host();
            await GetAsync(Browser(), "/Login", HttpStatusCode.Redirect);
            code = File.ReadAllText(Path.Combine(_dir, "data", "setup-code.txt")).Trim();
        }
        finally { Console.SetOut(console); }

        Assert.Contains("setup-code.txt", output.ToString());                  // says where the file is
        Assert.DoesNotContain(code, output.ToString());                         // and never what is in it
        Assert.DoesNotContain(code.Replace("-", ""), output.ToString());
    }

    [Fact]
    public void The_setup_code_is_checked_in_constant_time_and_forgotten_once_cleared()
    {
        var folder = Directory.CreateTempSubdirectory("helios-code-").FullName;
        var code = new SetupCode(folder, NullLogger<SetupCode>.Instance);
        Assert.False(code.Matches("AAAA-AAAA"));   // nothing made yet, so nothing matches
        code.Ensure();
        var made = File.ReadAllText(code.FilePath).Trim();
        Assert.True(code.Matches(made));
        Assert.False(code.Matches(made[..^1] + (made[^1] == 'A' ? 'B' : 'A')));
        Assert.False(code.Matches(null));
        code.Clear();
        Assert.False(code.Matches(made));
        Assert.False(File.Exists(code.FilePath));
        Assert.True(SetupCode.RequiredFor(Stranger));
        Assert.True(SetupCode.RequiredFor(ThisPc));      // this PC too: one rule
        Assert.False(SetupCode.RequiredFor(null));       // only an in-process request with no address at all (the tests) is exempt
    }

    [Theory]
    [InlineData("Plain name", false)]
    [InlineData("Caf\u00e9 \u65e5\u672c", false)]
    [InlineData("Evil\u202Egpj.exe", true)]    // turns the rest of the line around
    [InlineData("Zero\u200Bwidth", true)]
    [InlineData("Two\nlines", true)]
    public void Names_with_invisible_or_direction_changing_characters_are_refused(string name, bool refused) =>
        Assert.Equal(refused, Helios.Domain.DisplayText.HasHiddenCharacters(name));

    [Fact]
    public async Task A_category_with_a_direction_changing_character_is_refused_in_the_page()
    {
        var admin = await SetUpAdminAsync();
        var response = await SubmitAsync(admin, "/Admin/Library/Categories", "/Admin/Library/Categories?handler=Add", ("NewName", "Evil\u202Ename"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);   // the form is shown again with the reason
        Assert.Contains("direction-changing", await response.Content.ReadAsStringAsync());
        var page = await GetAsync(admin, "/Admin/Library/Categories");
        Assert.DoesNotContain("value=\"Evil", page);
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("\tcmd", "'\tcmd")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    public void A_csv_cell_that_a_spreadsheet_would_run_as_a_formula_is_defused(string cell, string expected) =>
        Assert.Equal(expected, Helios.Host.Audit.AuditLog.Cell(cell));

    private sealed class SteppedClock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Ahead;
    }

    [Fact]
    public async Task Over_https_the_sign_in_cookie_is_named_with_the_host_prefix_and_is_secure_for_this_host_only()
    {
        var factory = Host();
        var browser = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
        _disposables.Add(browser);
        var response = await SubmitAsync(browser, "/Setup", "/Setup",
            ("Input.UserName", "admin"), ("Input.Password", AdminPassword), ("Input.ConfirmPassword", AdminPassword), ("Input.AcceptTerms", "true"));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-helios.session=", StringComparison.Ordinal));
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);   // a Domain would let sub-domains read it
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);       // and the prefixed name is the one read back
    }

    [Fact]
    public async Task A_session_ends_thirty_days_after_sign_in_however_often_it_is_used()
    {
        var clock = new SteppedClock();
        Host(configure: s => { s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(clock); });
        var admin = await SetUpAdminAsync();
        var first = await admin.GetAsync("/");
        Assert.True(first.StatusCode == HttpStatusCode.OK, "first: " + Location(first));

        foreach (var day in new[] { 6, 12, 18, 24, 29 })   // used often, so the 7-day idle limit never applies; only the 30-day one can end it
        {
            clock.Ahead = TimeSpan.FromDays(day);
            var used = await admin.GetAsync("/");
            Assert.True(used.StatusCode == HttpStatusCode.OK, $"day {day}: " + Location(used));
        }

        clock.Ahead = TimeSpan.FromDays(31);
        var late = await admin.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, late.StatusCode);
        Assert.Contains("/Login", Location(late));
    }

    [Fact]
    public void A_cookie_without_a_start_time_counts_as_expired_and_the_limit_is_thirty_days()
    {
        var now = DateTimeOffset.UtcNow;
        var items = new Dictionary<string, string?>();
        Assert.True(SessionCookie.Expired(items, now));                                                              // made before the rule: sign in again
        items[SessionCookie.StartedKey] = now.AddDays(-29).ToUnixTimeSeconds().ToString();
        Assert.False(SessionCookie.Expired(items, now));
        items[SessionCookie.StartedKey] = now.AddDays(-31).ToUnixTimeSeconds().ToString();
        Assert.True(SessionCookie.Expired(items, now));
        Assert.True(SessionCookie.IsSessionCookie("helios.session"));
        Assert.True(SessionCookie.IsSessionCookie("__Host-helios.sessionC1"));
        Assert.False(SessionCookie.IsSessionCookie("helios.csrf"));
    }
}
