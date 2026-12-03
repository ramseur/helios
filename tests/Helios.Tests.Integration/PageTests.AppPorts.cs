// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.RegularExpressions;
using Helios.Host;
using Helios.Host.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Helios.Tests.Integration;

/// <summary>Each app on its own port: the admin saves a range, every app keeps one port (so its own browser origin), and a token works only on its own app's port.</summary>
public sealed partial class PageTests
{
    private const string AppPortsPage = "/Admin/AppPorts";

    private sealed class FakePortProbe(Func<int, bool> open) : IPortProbe
    {
        public List<string> Asked { get; } = [];

        public Task<bool> IsListeningAsync(string host, int port, CancellationToken ct)
        {
            lock (Asked) Asked.Add($"{host}:{port}");
            return Task.FromResult(open(port));
        }
    }

    /// <summary>A host where the given ports have something listening and the rest do not (the real probe would try real ports, which a test host has none of).</summary>
    private static Action<IServiceCollection> Listening(Func<int, bool> open) => services =>
    {
        services.RemoveAll<IPortProbe>();
        services.AddSingleton<IPortProbe>(new FakePortProbe(open));
    };

    private static Task<HttpResponseMessage> SavePortsAsync(HttpClient admin, string http, string https = "") =>
        SubmitAsync(admin, AppPortsPage, AppPortsPage + "?handler=Save", ("HttpPorts", http), ("HttpsPorts", https));

    private static int PortOf(string frameUrl) => int.Parse(Regex.Match(frameUrl, @"^http://127\.0\.0\.1:(\d+)/t/").Groups[1].Value);

    private static HttpRequest RequestAt(string scheme, string host, int? port) =>
        new DefaultHttpContext { Request = { Scheme = scheme, Host = port is int p ? new HostString(host, p) : new HostString(host) } }.Request;

    [Fact]
    public async Task An_admin_saves_app_ports_and_it_is_audited_and_bad_ranges_are_refused_in_plain_words()
    {
        Host();
        var admin = await SetUpAdminAsync();
        Assert.Contains("Separate ports are turned off", await GetAsync(admin, AppPortsPage));

        var saved = await SavePortsAsync(admin, "5200-5203");
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var page = WebUtility.HtmlDecode(await GetAsync(admin, AppPortsPage));
        Assert.Contains("Apps open on their own ports", page);
        Assert.Contains("0 of 4 are in use", page);
        Assert.Contains("value=\"5200-5203\"", page);
        Assert.Contains("Restart Helios to open the saved ports", page);   // Helios opens http ports when it starts, so a changed range needs a restart
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Changed the app ports" && e.Details!.Contains("5200-5203"));

        foreach (var (http, https, expected) in new[]
        {
            ("abc", "", "type a range like"),
            ("5200-5900", "", "at most 500"),
            ("100-200", "", "between 1024 and 65535"),
            ("5300-5290", "", "must not be after"),
            ("5443-5445", "", "listens on"),                                 // Helios's own https port
            ("5200-5210", "5205-5215", "can't share a port"),
        })
        {
            var refused = await SavePortsAsync(admin, http, https);
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);              // the form again, with the reason
            Assert.Contains(expected, WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync()));
        }

        await SavePortsAsync(admin, "");                                      // empty turns it off again
        Assert.Contains("Separate ports are turned off", await GetAsync(admin, AppPortsPage));
    }

    [Fact]
    public async Task With_ports_saved_each_app_opens_on_its_own_port_keeps_it_and_its_token_works_on_no_other_port()
    {
        var apps = LibraryHost(Listening(_ => true));
        var admin = await SetUpAdminAsync();
        await SavePortsAsync(admin, "5200-5201");
        var one = await AddBundleAppAsync(admin, "One", Path.Combine(apps, "Pixel Bundle"));
        WriteBundle(Path.Combine(apps, "Second Bundle"), "v1");
        var two = await AddBundleAppAsync(admin, "Two", Path.Combine(apps, "Second Bundle"));

        var frameOne = await FrameUrlAsync(admin, await OpenAppAsync(admin, one));
        var frameTwo = await FrameUrlAsync(admin, await OpenAppAsync(admin, two));
        Assert.Equal(5200, PortOf(frameOne));
        Assert.Equal(5201, PortOf(frameTwo));                                 // two apps, two origins
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(frameTwo)).StatusCode);

        // the same app keeps its port when opened again
        Assert.Equal(5200, PortOf(await FrameUrlAsync(admin, await OpenAppAsync(admin, one))));

        // the point of it all: app two's token on app one's port, on a port outside the range, or on a page that isn't an app file, gets nothing
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(frameTwo.Replace(":5201", ":5200"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(frameTwo.Replace(":5201", ":5300"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("http://127.0.0.1:5201/")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(frameTwo.Replace("http://127.0.0.1:5201", "http://127.0.0.1"))).StatusCode); // the old shared address is closed too
    }

    [Fact]
    public async Task A_range_cannot_shrink_below_a_port_an_app_already_has_because_that_would_move_it_and_lose_its_saves()
    {
        var apps = LibraryHost(Listening(_ => true));
        var admin = await SetUpAdminAsync();
        await SavePortsAsync(admin, "5200-5203");
        var one = await AddBundleAppAsync(admin, "One", Path.Combine(apps, "Pixel Bundle"));
        WriteBundle(Path.Combine(apps, "Second Bundle"), "v1");
        var two = await AddBundleAppAsync(admin, "Two", Path.Combine(apps, "Second Bundle"));
        await FrameUrlAsync(admin, await OpenAppAsync(admin, one));    // slot 0
        await FrameUrlAsync(admin, await OpenAppAsync(admin, two));    // slot 1

        var tooSmall = await SavePortsAsync(admin, "5200");
        Assert.Equal(HttpStatusCode.OK, tooSmall.StatusCode);
        Assert.Contains("Two already has port number 2", WebUtility.HtmlDecode(await tooSmall.Content.ReadAsStringAsync()));
        Assert.Contains("value=\"5200-5203\"", WebUtility.HtmlDecode(await GetAsync(admin, AppPortsPage)));   // nothing changed

        Assert.Equal(HttpStatusCode.Redirect, (await SavePortsAsync(admin, "5200-5201")).StatusCode);        // exactly enough is fine
        Assert.Equal(HttpStatusCode.Redirect, (await SavePortsAsync(admin, "6000-6009")).StatusCode);        // and a bigger or different one is too
    }

    [Fact]
    public async Task A_removed_apps_port_is_reused_and_when_every_port_is_taken_the_next_app_is_told_why()
    {
        var apps = LibraryHost(Listening(_ => true));
        var admin = await SetUpAdminAsync();
        await SavePortsAsync(admin, "5200");                                  // a single port
        var one = await AddBundleAppAsync(admin, "One", Path.Combine(apps, "Pixel Bundle"));
        WriteBundle(Path.Combine(apps, "Second Bundle"), "v1");
        var two = await AddBundleAppAsync(admin, "Two", Path.Combine(apps, "Second Bundle"));

        Assert.Equal(5200, PortOf(await FrameUrlAsync(admin, await OpenAppAsync(admin, one))));

        var full = WebUtility.HtmlDecode(await GetAsync(admin, $"/Launch?session={await OpenAppAsync(admin, two)}"));
        Assert.Contains("Every app port is already in use", full);
        Assert.DoesNotContain("<iframe", full);

        await SubmitAsync(admin, "/Admin/Library", $"/Admin/Library?handler=Remove&id={one}");
        Assert.Equal(5200, PortOf(await FrameUrlAsync(admin, await OpenAppAsync(admin, two))));   // the freed port goes to the next app
    }

    [Fact]
    public async Task Without_saved_ports_apps_share_the_address_as_before_and_a_range_for_the_other_scheme_changes_nothing()
    {
        var apps = LibraryHost(Listening(_ => true));
        var admin = await SetUpAdminAsync();
        var one = await AddBundleAppAsync(admin, "One", Path.Combine(apps, "Pixel Bundle"));
        Assert.StartsWith("http://127.0.0.1/t/", await FrameUrlAsync(admin, await OpenAppAsync(admin, one)));

        await SavePortsAsync(admin, "", "6200-6203");                         // only https ports: this person came in over http
        Assert.StartsWith("http://127.0.0.1/t/", await FrameUrlAsync(admin, await OpenAppAsync(admin, one)));
    }

    [Fact]
    public void Port_ranges_are_read_strictly_and_the_app_address_gets_its_own_port_per_app()
    {
        Assert.True(PortRange.TryParse("5200-5219", "x", out var range, out _));
        Assert.Equal(20, range!.Count);
        Assert.Equal(5203, range.PortFor(3));
        Assert.True(PortRange.TryParse(" 5200 ", "x", out var single, out _));
        Assert.Equal(1, single!.Count);
        Assert.True(PortRange.TryParse("", "x", out var none, out var noError));
        Assert.Null(none); Assert.Null(noError);
        foreach (var bad in new[] { "5200-", "-5200", "a-b", "5200-5199", "1000-1010", "5200-70000", "5200-5800" })
            Assert.False(PortRange.TryParse(bad, "x", out _, out var error), bad);

        var options = new AppOriginOptions(null);
        Assert.Equal("http://127.0.0.1:5203", AppAddress.For(RequestAt("http", "localhost", 5171), options, range, 3));
        Assert.Equal("https://localhost:6200", AppAddress.For(RequestAt("https", "127.0.0.1", 5443), options, new PortRange(6200, 6219), 0));
        Assert.Equal("http://127.0.0.1:5171", AppAddress.For(RequestAt("http", "localhost", 5171), options));      // no range: the old shared address
        Assert.Equal("http://192.168.1.5:5200", AppAddress.For(RequestAt("http", "192.168.1.5", 5171), options, range, 0)); // another address: the same host on the app's own port
        Assert.Null(AppAddress.For(RequestAt("http", "192.168.1.5", 5171), options));                              // no ports: no address of its own

        var named = new AppOriginOptions("apps.home:8443");
        Assert.Equal("http://apps.home:5200", AppAddress.For(RequestAt("http", "helios.home", 5171), named, range, 0)); // the configured port is replaced by the app's
        Assert.Null(AppAddress.For(RequestAt("http", "apps.home", 5171), named, range, 0));                              // never the portal's own host

        var ranges = new AppPortRanges(range, new PortRange(6200, 6219));
        Assert.Equal(3, AppAddress.SlotFor(RequestAt("http", "127.0.0.1", 5203), options, ranges));
        Assert.Equal(1, AppAddress.SlotFor(RequestAt("https", "127.0.0.1", 6201), options, ranges));
        Assert.Null(AppAddress.SlotFor(RequestAt("http", "127.0.0.1", 6201), options, ranges));                     // an https port over http
        Assert.Null(AppAddress.SlotFor(RequestAt("http", "127.0.0.1", 5171), options, ranges));                     // the portal's own port
        Assert.Null(AppAddress.SlotFor(RequestAt("http", "other.example", 5203), named, ranges));                   // a different host than the configured app host
    }

    [Fact]
    public async Task An_app_whose_port_has_nothing_listening_says_so_plainly_and_can_still_be_opened_anyway()
    {
        var apps = LibraryHost(Listening(port => port != 5200));              // 5200 is not set up; the rest are
        var admin = await SetUpAdminAsync();
        await SavePortsAsync(admin, "5200-5201");
        var one = await AddBundleAppAsync(admin, "One", Path.Combine(apps, "Pixel Bundle"));

        var session = await OpenAppAsync(admin, one);
        var page = WebUtility.HtmlDecode(await GetAsync(admin, $"/Launch?session={session}"));
        Assert.Contains("Nothing is listening on 127.0.0.1:5200", page);
        Assert.Contains("urls setting", page);                                // and what to do about it
        Assert.DoesNotContain("<iframe", page);                               // not a blank frame
        Assert.Contains("Open it anyway", page);

        var anyway = WebUtility.HtmlDecode(await GetAsync(admin, $"/Launch?session={session}&anyway=true"));
        Assert.Contains("<iframe", anyway);                                   // a proxy or firewall setup the check can't see
    }

    [Fact]
    public async Task Opening_an_app_with_no_ports_saved_never_asks_whether_a_port_is_open()
    {
        var probe = new FakePortProbe(_ => false);
        var apps = LibraryHost(services => { services.RemoveAll<IPortProbe>(); services.AddSingleton<IPortProbe>(probe); });
        var admin = await SetUpAdminAsync();
        var one = await AddBundleAppAsync(admin, "One", Path.Combine(apps, "Pixel Bundle"));

        Assert.Contains("<iframe", await GetAsync(admin, $"/Launch?session={await OpenAppAsync(admin, one)}"));
        Assert.Empty(probe.Asked);                                            // the shared address is the portal's own port: certainly there
    }

    [Fact]
    public async Task Check_ports_says_which_saved_ports_have_something_listening_and_which_do_not()
    {
        Host(configure: Listening(port => port is 5200 or 5201));
        var admin = await SetUpAdminAsync();

        var none = await SubmitAsync(admin, AppPortsPage, AppPortsPage + "?handler=Check");
        Assert.Contains("Save a range first", WebUtility.HtmlDecode(await none.Content.ReadAsStringAsync()));
        Assert.DoesNotContain("Check ports", await GetAsync(admin, AppPortsPage));   // nothing to check yet

        await SavePortsAsync(admin, "5200-5203");
        var half = WebUtility.HtmlDecode(await (await SubmitAsync(admin, AppPortsPage, AppPortsPage + "?handler=Check")).Content.ReadAsStringAsync());
        Assert.Contains("2 of 4 listening", half);
        Assert.Contains("Not listening:", half);
        Assert.Contains("5202-5203", half);
        Assert.Contains("never leaves this computer", half);                         // what the test can't see is stated
    }

    [Fact]
    public async Task Check_ports_with_every_port_listening_reports_all_of_them()
    {
        Host(configure: Listening(_ => true));
        var admin = await SetUpAdminAsync();
        await SavePortsAsync(admin, "5200-5203");

        var all = WebUtility.HtmlDecode(await (await SubmitAsync(admin, AppPortsPage, AppPortsPage + "?handler=Check")).Content.ReadAsStringAsync());

        Assert.Contains("4 of 4 listening", all);
        Assert.DoesNotContain("Not listening:", all);
    }

    [Fact]
    public async Task The_real_probe_sees_an_open_port_and_a_closed_one_and_ports_are_listed_as_ranges()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var open = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var probe = new TcpPortProbe();

        Assert.True(await probe.IsListeningAsync("127.0.0.1", open, CancellationToken.None));
        listener.Stop();
        Assert.False(await probe.IsListeningAsync("127.0.0.1", open, CancellationToken.None));   // the same port once nothing is behind it

        Assert.Equal("5200-5201, 5203, 5210", TcpPortProbe.Describe([5203, 5200, 5210, 5201]));
        Assert.Equal("", TcpPortProbe.Describe([]));
        Assert.Equal("5200", TcpPortProbe.Describe([5200]));
    }

    [Fact]
    public async Task App_ports_are_set_on_the_Security_page_and_the_App_ports_page_shows_the_app_address_and_the_check()
    {
        Host();
        var admin = await SetUpAdminAsync();

        var https = WebUtility.HtmlDecode(await GetAsync(admin, "/Admin/Secure"));
        Assert.DoesNotContain("aria-label=\"Security sections\"", https);             // no tabs any more: one page
        Assert.Contains("id=\"ports\"", https);
        Assert.Contains("action=\"/Admin/AppPorts?handler=Save\"", https);              // the App ports form is on Security
        Assert.Contains("name=\"HttpsPorts\"", https);

        var ports = WebUtility.HtmlDecode(await GetAsync(admin, AppPortsPage));
        Assert.DoesNotContain("aria-label=\"Security sections\"", ports);
        Assert.Contains("href=\"/Admin/Secure#ports\"", ports);                         // and back

        // the app address: a different host from the one signed in at
        Assert.Contains("You are signing in at", ports);
        Assert.Contains("Apps are opened at", ports);
        Assert.Contains("127.0.0.1", ports);
        Assert.Contains("on the same port", ports);                                 // no ports saved yet
        var saved = await SavePortsAsync(admin, "5200-5201");
        Assert.Equal("/Admin/Secure#ports", Location(saved));                           // saving goes back to Security
        Assert.Contains("on each app's own port", WebUtility.HtmlDecode(await GetAsync(admin, AppPortsPage)));
    }

    [Fact]
    public async Task Until_an_admin_saves_something_the_default_range_applies_and_saving_empty_turns_it_off_for_good()
    {
        Host(defaultAppPorts: AppPortDefaults.Standard);
        var admin = await SetUpAdminAsync();
        var page = WebUtility.HtmlDecode(await GetAsync(admin, AppPortsPage));
        Assert.Contains("value=\"5200-5219\"", page);
        Assert.Contains("Apps open on their own ports", page);
        Assert.DoesNotContain("Restart Helios to open the saved ports", page);   // the default is what was opened at start

        await SavePortsAsync(admin, "");
        Assert.Contains("Separate ports are turned off", await GetAsync(admin, AppPortsPage));   // an empty save is a choice, not "never chosen"
    }

    [Theory]
    [InlineData(null, "5200-5219")]
    [InlineData("6000-6009", "6000-6009")]
    [InlineData("none", null)]
    [InlineData("NONE", null)]
    [InlineData("junk", "5200-5219")]   // an unreadable setting falls back to the standard range, not to no isolation
    public void The_default_app_port_range_comes_from_one_setting(string? setting, string? expected) =>
        Assert.Equal(expected, AppPortDefaults.From(setting).Http?.ToString());

    [Fact]
    public void The_http_range_to_open_at_start_is_read_from_the_saved_setting_or_the_default()
    {
        var folder = Directory.CreateTempSubdirectory("helios-startup-").FullName;
        var db = Path.Combine(folder, "helios.db");
        var standard = AppPortDefaults.From(null);
        Assert.Equal("5200-5219", AppPortSettings.HttpRangeAtStartup(db, standard)?.ToString());   // no database yet: a new host

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
        {
            connection.Open();
            using var create = connection.CreateCommand();
            create.CommandText = "CREATE TABLE HostSettings (Key TEXT PRIMARY KEY, Value TEXT NOT NULL)";
            create.ExecuteNonQuery();
        }
        Assert.Equal("5200-5219", AppPortSettings.HttpRangeAtStartup(db, standard)?.ToString());   // a table with nothing saved

        void Save(string value)
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO HostSettings (Key, Value) VALUES ('apps.ports.http', $v)";
            command.Parameters.AddWithValue("$v", value);
            command.ExecuteNonQuery();
        }
        Save("7000-7004");
        Assert.Equal("7000-7004", AppPortSettings.HttpRangeAtStartup(db, standard)?.ToString());
        Save("");
        Assert.Null(AppPortSettings.HttpRangeAtStartup(db, standard));                              // saved as none
    }
}
