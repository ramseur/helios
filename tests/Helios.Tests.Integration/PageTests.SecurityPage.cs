// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Host;
using Helios.Host.Acme;
using Helios.Host.Network;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>
/// The Security page as designed in doc/design/admin-secure.html (status first, one choice of how people reach Helios with its steps, App ports on
/// view, the rest under Advanced) and the device check page (doc/design/device-check.html).
/// </summary>
public sealed partial class PageTests
{
    private static int Count(string text, string part) => (text.Length - text.Replace(part, "").Length) / part.Length;

    [Fact]
    public async Task With_nothing_set_up_the_page_says_so_and_offers_the_four_ways_with_the_public_ip_address_first()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var page = WebUtility.HtmlDecode(await GetAsync(admin, SecurePage));

        Assert.Contains("Not set up yet", page);
        Assert.Contains("Off: no certificate is installed", page);
        Assert.Contains("Only this PC", page);                                         // reached by
        foreach (var way in new[] { "Only on this PC", "Over the internet, with this network's public IP address", "With my own domain name", "On my home network only, not the internet" })
            Assert.Contains(way, page);
        Assert.Contains("Set up the public IP address", page);                         // the recommended steps are shown
        Assert.Contains("No public IPv6 address on this PC", page);
        Assert.Contains("forward these ports to this PC <code>192.168.1.20</code>", page);         // this PC's address on the home network
        Assert.Contains("<details class=\"alt-path sec-advanced\">", page);             // Advanced is folded
        Assert.Equal(1, Count(page, "?handler=HomeCreate"));                            // the home certificate only once, under Advanced

        var home = WebUtility.HtmlDecode(await GetAsync(admin, SecurePage + "?reach=home"));
        Assert.Contains("Set up the home network certificate", home);
        Assert.Equal(1, Count(home, "?handler=HomeCreate"));                            // moved up to the steps, not repeated under Advanced

        Assert.Contains("Set up the public IP address", WebUtility.HtmlDecode(await GetAsync(admin, SecurePage + "?reach=nonsense")));
        Assert.Contains("Set up your domain name", WebUtility.HtmlDecode(await GetAsync(admin, SecurePage + "?reach=domain")));
    }

    [Fact]
    public async Task With_a_public_ip_certificate_the_status_box_gives_the_address_to_type_and_where_apps_open()
    {
        Host();
        var admin = await AdminAtAsync("https://1.2.3.4:5443");
        await SavePortsAsync(admin, "", "6200-6219");
        var store = _factory!.Services.GetRequiredService<CertificateStore>();
        _factory.Services.GetRequiredService<HttpsOptions>().Listening = true; // as LivePorts sets it once the port is open (the test server has no real ports)

        Assert.Null(store.Install(AddressCertificate("1.2.3.4", "2600:1f18::1"), null, "pw"));
        var page = WebUtility.HtmlDecode(await GetAsync(admin, SecurePage));
        Assert.Contains("id=\"share-url\">https://1.2.3.4:5443</p>", page);
        Assert.Contains("data-copy=\"share-url\"", page);
        Assert.Contains("href=\"/Check\"", page);                                      // Check a device
        Assert.Contains("[2600:1f18::1], each on its own port: https 6200-6219 (0 of 20 in use)", page);
        Assert.Contains("Separate from your sign-in", page);
        Assert.Contains("A certificate you installed", page);

        Assert.Null(store.Install(AddressCertificate("1.2.3.4"), null, "pw"));       // no second address
        page = WebUtility.HtmlDecode(await GetAsync(admin, SecurePage));
        Assert.Contains("The same address, each on its own port", page);
        Assert.Contains("Kept apart by ports", page);
    }

    [Fact]
    public async Task Get_certificate_saves_and_asks_at_once_then_offers_the_real_certificate_and_only_on_this_pc_stops_it_all()
    {
        var (fake, _) = AcmeHost();
        var admin = await SetUpAdminAsync();
        fake.Respond = _ => Issued("1.2.3.4", 6);

        var got = WebUtility.HtmlDecode(await PostAsync(admin, "Setup", ("Reach", "ip"), ("AutoDomain", "1.2.3.4"), ("AutoTerms", "true"), ("AutoTest", "true")));
        Assert.Contains("Certificate installed for 1.2.3.4", got);
        Assert.True(fake.Last!.UseStaging);
        Assert.Contains("Get the real certificate", got);                              // the test worked: now the real one
        Assert.Contains("This network's public IP address", got);                      // reached by

        await PostAsync(admin, "Real");
        Assert.False(fake.Last!.UseStaging);
        Assert.False(_factory!.Services.GetRequiredService<AcmeSettingsStore>().Read().UseStaging);

        var refused = WebUtility.HtmlDecode(await PostAsync(admin, "Setup", ("AutoDomain", "192.168.1.20"), ("AutoTerms", "true")));
        Assert.Contains("private or local address", refused);                          // nothing is asked for a refused address
        Assert.Equal(2, fake.Calls);

        var local = WebUtility.HtmlDecode(await PostAsync(admin, "LocalOnly"));
        Assert.Contains("set up for this PC only", local);
        Assert.False(_factory.Services.GetRequiredService<AcmeSettingsStore>().Read().Enabled);
        Assert.False(_factory.Services.GetRequiredService<NetworkSettingsStore>().Current.RedirectToHttps);
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Set Helios to be used only on this PC");
    }

    [Fact]
    public async Task Renewals_failing_near_expiry_are_shown_above_everything_with_a_renew_button()
    {
        var (fake, _) = AcmeHost();
        var admin = await SetUpAdminAsync();
        fake.Respond = _ => Issued("1.2.3.4", 1);                                      // a day left: close to expiry
        await PostAsync(admin, "Setup", ("AutoDomain", "1.2.3.4"), ("AutoTerms", "true"));
        _factory!.Services.GetRequiredService<AcmeSettingsStore>().Update(s => { s.LastAttemptOk = false; s.LastAttemptMessage = "Connection refused on port 80."; });

        var page = WebUtility.HtmlDecode(await GetAsync(admin, SecurePage));
        Assert.Contains("Renewing the certificate has not worked since", page);
        Assert.Contains("Let's Encrypt said: Connection refused on port 80.", page);
        Assert.Contains("role=\"alert\"", page);
    }

    [Fact]
    public async Task The_device_check_page_needs_no_sign_in_and_may_ask_only_the_apps_address()
    {
        Host();
        await SetUpAdminAsync();
        var visitor = Browser();                                                       // not signed in

        var check = await visitor.GetAsync("/Check");
        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var html = WebUtility.HtmlDecode(await check.Content.ReadAsStringAsync());
        Assert.Contains("Is this device ready?", html);
        Assert.Contains("data-apps=\"http://127.0.0.1\"", html);                       // on localhost, apps use 127.0.0.1
        Assert.Contains("/js/check.", html);
        Assert.Contains("connect-src 'self' http://127.0.0.1;", string.Join(' ', check.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("require-corp", check.Headers.GetValues("Cross-Origin-Embedder-Policy").Single()); // isolated, so "threads" means what it will in an app

        // Other pages keep connect-src to themselves.
        Assert.DoesNotContain("127.0.0.1", string.Join(' ', (await visitor.GetAsync("/Login")).Headers.GetValues("Content-Security-Policy")));

        // The apps' address answers "are you there?" for anyone, and nothing more.
        var ping = await visitor.GetAsync("http://127.0.0.1/t/ping");
        Assert.Equal("helios", await ping.Content.ReadAsStringAsync());
        Assert.Equal("*", ping.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("http://127.0.0.1/t/ping/more")).StatusCode);
    }
}
