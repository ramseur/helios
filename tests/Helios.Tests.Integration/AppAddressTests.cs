// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Library;
using Microsoft.AspNetCore.Http;

namespace Helios.Tests.Integration;

/// <summary>What the app address looks like when Helios sits behind a proxy that makes the visit look like https (the proxy passes the Host header with its port).</summary>
public sealed class AppAddressTests
{
    private static HttpRequest Visit(string host, bool https)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = https ? "https" : "http";
        context.Request.Host = HostString.FromUriComponent(host);
        return context.Request;
    }

    private static readonly AppPortRanges Ranges = new(new PortRange(5200, 5219), new PortRange(5400, 5419));

    [Fact]
    public void Behind_a_proxy_an_https_visit_gets_an_https_app_address_on_the_apps_own_https_port()
    {
        var options = new AppOriginOptions("apps.example.com");
        var visit = Visit("helios.example.com", https: true);
        Assert.Equal("https://apps.example.com:5403", AppAddress.For(visit, options, Ranges.For(visit.IsHttps), 3));
        var plain = Visit("helios.example.com", https: false);
        Assert.Equal("http://apps.example.com:5203", AppAddress.For(plain, options, Ranges.For(plain.IsHttps), 3));
    }

    [Fact]
    public void An_app_request_is_matched_to_its_slot_only_on_a_port_of_the_visits_own_scheme_and_the_app_host()
    {
        var options = new AppOriginOptions("apps.example.com");
        Assert.Equal(3, AppAddress.SlotFor(Visit("apps.example.com:5403", true), options, Ranges));
        Assert.Null(AppAddress.SlotFor(Visit("apps.example.com:5203", true), options, Ranges));     // an http port seen as https
        Assert.Null(AppAddress.SlotFor(Visit("apps.example.com:5403", false), options, Ranges));    // an https port seen as http
        Assert.Null(AppAddress.SlotFor(Visit("helios.example.com:5403", true), options, Ranges));   // the portal's own host name
        Assert.Null(AppAddress.SlotFor(Visit("apps.example.com", true), options, Ranges));          // a proxy that drops the port
    }

    [Fact]
    public void Without_an_app_host_an_app_shares_the_portals_host_on_its_own_port_and_without_ports_there_is_no_address()
    {
        var visit = Visit("helios.example.com", https: true);
        Assert.Equal("https://helios.example.com:5403", AppAddress.For(visit, new AppOriginOptions(null), Ranges.For(true), 3));
        Assert.Null(AppAddress.For(visit, new AppOriginOptions(null)));                                  // no ports: it would be the portal's own origin
        Assert.Equal("https://[2600:1f18::1]:5403", AppAddress.For(Visit("1.2.3.4:5443", true), new AppOriginOptions(null), Ranges.For(true), 3, "[2600:1f18::1]"));
        Assert.Equal("https://apps.example.com:5403", AppAddress.For(visit, new AppOriginOptions("apps.example.com"), Ranges.For(true), 3, "[2600:1f18::1]")); // the admin's choice wins
    }

    [Theory]
    [InlineData("1.2.3.4:5443", true, "1.2.3.4,2600:1f18::1", "[2600:1f18::1]")]           // public IPv4 visit: the public IPv6 address
    [InlineData("[2600:1f18::1]:5443", true, "1.2.3.4,2600:1f18::1", "1.2.3.4")]           // and the reverse
    [InlineData("1.2.3.4:5443", true, "1.2.3.4,5.6.7.8,2600:1f18::1", "[2600:1f18::1]")]   // the other family first
    [InlineData("1.2.3.4:5443", true, "1.2.3.4", null)]                                    // nothing else on the certificate
    [InlineData("1.2.3.4:5443", true, "1.2.3.4,192.168.1.5", null)]                        // a private address is not as reachable as the public one
    [InlineData("1.2.3.4:5443", false, "1.2.3.4,2600:1f18::1", null)]                      // plain http: no certificate in use
    [InlineData("play.example.com", true, "play.example.com,2600:1f18::1", null)]          // a visit by name (the domain path comes later)
    [InlineData("127.0.0.1:5443", true, "127.0.0.1,192.168.1.5", null)]                    // on this PC localhost and 127.0.0.1 swap instead
    public void The_other_address_comes_from_the_certificate(string host, bool https, string names, string? expected) =>
        Assert.Equal(expected, AppAddress.OtherAddress(Visit(host, https), names.Split(',')));

    [Theory]
    [InlineData("http://localhost:5171", true)]
    [InlineData("https://helios.example.com", true)]
    [InlineData("http://192.168.1.20:5000", true)]
    [InlineData("http://[::1]:5000", true)]
    [InlineData("https://evil.example; script-src *", false)]   // a space or semicolon would add to the policy
    [InlineData("https://evil.example/path", false)]
    [InlineData("https://evil.example\r\nX: y", false)]
    [InlineData("ftp://host", false)]
    [InlineData("", false)]
    [InlineData("localhost:5171", false)]
    public void The_portal_address_in_a_launch_token_is_only_ever_a_plain_scheme_host_and_port(string origin, bool plain) =>
        Assert.Equal(plain, LaunchTokens.IsPlainOrigin(origin));

    [Fact]
    public void A_token_made_with_an_odd_portal_address_is_refused_when_read()
    {
        var tokens = new LaunchTokens(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        Assert.NotNull(tokens.Read(tokens.Issue(1, "abc", "https://helios.example.com:5443")));
        Assert.Null(tokens.Read(tokens.Issue(1, "abc", "https://evil.example; script-src *")));
    }

    [Fact]
    public void Resolving_a_file_gives_its_path_when_it_is_there_and_nothing_when_it_is_missing_hidden_or_outside()
    {
        var folder = Directory.CreateTempSubdirectory("helios-resolve-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "app"));
            File.WriteAllText(Path.Combine(folder, "app", "index.html"), "x");
            File.WriteAllText(Path.Combine(folder, "app", ".hidden"), "x");
            var plan = new LaunchPlan(new Helios.Domain.LibraryItem(), folder, "app/index.html", [], null, null);

            Assert.Equal(Path.Combine(folder, "app", "index.html"), AppLauncher.Resolve(plan, "app/index.html"));
            Assert.Equal(Path.Combine(folder, "app", "index.html"), AppLauncher.Resolve(plan, ""));          // the entry page
            Assert.Null(AppLauncher.Resolve(plan, "app/missing.js"));                                          // a missing file is nothing, not an error
            Assert.Null(AppLauncher.Resolve(plan, "missing/dir/file.js"));
            Assert.Null(AppLauncher.Resolve(plan, "app/.hidden"));
            Assert.Null(AppLauncher.Resolve(plan, "../app/index.html"));
            Assert.Null(AppLauncher.Resolve(plan, "app\\index.html"));
            Assert.Null(AppLauncher.Resolve(plan, "C:/app/index.html"));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}

