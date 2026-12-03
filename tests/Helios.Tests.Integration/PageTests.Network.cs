// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Host;
using Helios.Host.Acme;
using Helios.Host.Network;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>Trusted reverse proxies, the redirect to HTTPS, and HSTS.</summary>
public sealed partial class PageTests
{
    private static HttpContext Visit(string peer, string scheme = "http", string host = "192.168.1.20:5000", string path = "/Login", int localPort = 5000)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        context.Connection.LocalPort = localPort;
        context.Request.Scheme = scheme;
        context.Request.Host = new HostString(host);
        context.Request.Path = path;
        context.Request.QueryString = new QueryString("?x=1");
        return context;
    }

    private (NetworkMiddleware Middleware, NetworkSettingsStore Settings, Func<bool> Reached) NetworkSetup(bool certificate, bool listening = true, Action<NetworkSettings>? configure = null)
    {
        var folder = Directory.CreateTempSubdirectory("helios-net-").FullName;
        var settings = new NetworkSettingsStore(folder);
        if (configure is not null) settings.Update(configure);
        var store = new CertificateStore(folder, new EphemeralDataProtectionProvider());
        if (certificate) Assert.Null(store.Install(MakePfx(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30), "pw"), null, "pw"));
        var reached = false;
        var middleware = new NetworkMiddleware(_ => { reached = true; return Task.CompletedTask; }, settings, store, new HttpsOptions(5443, listening), new AcmeOptions(5080, true));
        return (middleware, settings, () => reached);
    }

    [Fact]
    public async Task A_listed_proxy_is_believed_about_the_visitor_and_anyone_else_is_not()
    {
        var (middleware, _, _) = NetworkSetup(false, configure: s => s.TrustedProxies = ["10.0.0.5", "192.168.0.0/16"]);

        var behindProxy = Visit("10.0.0.5");
        behindProxy.Request.Headers["X-Forwarded-For"] = "203.0.113.9";
        behindProxy.Request.Headers["X-Forwarded-Proto"] = "https";
        behindProxy.Request.Headers["X-Forwarded-Host"] = "play.example.com";
        await middleware.InvokeAsync(behindProxy);
        Assert.Equal(IPAddress.Parse("203.0.113.9"), behindProxy.Connection.RemoteIpAddress);
        Assert.True(behindProxy.Request.IsHttps);
        Assert.Equal("play.example.com", behindProxy.Request.Host.Value);

        // Two proxies in a row: the visitor is the last address that is not itself a listed proxy.
        var chained = Visit("10.0.0.5");
        chained.Request.Headers["X-Forwarded-For"] = "6.6.6.6, 203.0.113.9, 192.168.4.4";
        await middleware.InvokeAsync(chained);
        Assert.Equal(IPAddress.Parse("203.0.113.9"), chained.Connection.RemoteIpAddress);

        // Someone who is not a listed proxy cannot choose their own address, scheme or host.
        var stranger = Visit("198.51.100.7");
        stranger.Request.Headers["X-Forwarded-For"] = "203.0.113.9";
        stranger.Request.Headers["X-Forwarded-Proto"] = "https";
        stranger.Request.Headers["X-Forwarded-Host"] = "evil.example";
        await middleware.InvokeAsync(stranger);
        Assert.Equal(IPAddress.Parse("198.51.100.7"), stranger.Connection.RemoteIpAddress);
        Assert.False(stranger.Request.IsHttps);
        Assert.Equal("192.168.1.20:5000", stranger.Request.Host.Value);

        // Junk in the headers is ignored.
        var junk = Visit("10.0.0.5");
        junk.Request.Headers["X-Forwarded-For"] = "not-an-address";
        junk.Request.Headers["X-Forwarded-Proto"] = "javascript";
        junk.Request.Headers["X-Forwarded-Host"] = "bad host/<script>";
        await middleware.InvokeAsync(junk);
        Assert.Equal(IPAddress.Parse("10.0.0.5"), junk.Connection.RemoteIpAddress);
        Assert.False(junk.Request.IsHttps);
        Assert.Equal("192.168.1.20:5000", junk.Request.Host.Value);
    }

    [Fact]
    public async Task Plain_HTTP_from_other_devices_goes_to_HTTPS_but_never_localhost_or_the_authority_check()
    {
        var (middleware, _, reached) = NetworkSetup(true, configure: s => s.RedirectToHttps = true);

        var other = Visit("192.168.1.30");
        await middleware.InvokeAsync(other);
        Assert.Equal(308, other.Response.StatusCode);
        Assert.Equal("https://192.168.1.20:5443/Login?x=1", other.Response.Headers.Location.ToString());
        Assert.False(reached());

        var (local, _, localReached) = NetworkSetup(true, configure: s => s.RedirectToHttps = true);
        var onThisPc = Visit("127.0.0.1", host: "localhost:5000");
        await local.InvokeAsync(onThisPc);
        Assert.True(localReached()); // never lock the admin out of their own PC

        var (check, _, checkReached) = NetworkSetup(true, configure: s => s.RedirectToHttps = true);
        var authority = Visit("203.0.113.1", path: "/.well-known/acme-challenge/abcdefgh12345678", localPort: 5080);
        await check.InvokeAsync(authority);
        Assert.True(checkReached()); // the check must be answered over plain HTTP

        var (secureAlready, _, secureReached) = NetworkSetup(true, configure: s => s.RedirectToHttps = true);
        await secureAlready.InvokeAsync(Visit("192.168.1.30", scheme: "https"));
        Assert.True(secureReached());
    }

    [Fact]
    public async Task There_is_no_redirect_without_a_certificate_an_open_secure_port_or_the_setting()
    {
        foreach (var (certificate, listening, on) in new[] { (false, true, true), (true, false, true), (true, true, false) })
        {
            var (middleware, _, reached) = NetworkSetup(certificate, listening, s => s.RedirectToHttps = on);
            await middleware.InvokeAsync(Visit("192.168.1.30"));
            Assert.True(reached());
        }
    }

    [Fact]
    public async Task HSTS_is_sent_only_over_HTTPS_and_only_when_turned_on()
    {
        var (on, _, _) = NetworkSetup(true, configure: s => s.Hsts = true);
        var secure = Visit("192.168.1.30", scheme: "https");
        await on.InvokeAsync(secure);
        await secure.Response.StartAsync();
        Assert.Equal(NetworkMiddleware.HstsValue, secure.Response.Headers.StrictTransportSecurity.ToString());

        var plain = Visit("127.0.0.1", host: "localhost:5000");
        await on.InvokeAsync(plain);
        await plain.Response.StartAsync();
        Assert.False(plain.Response.Headers.ContainsKey("Strict-Transport-Security"));

        var (off, _, _) = NetworkSetup(true);
        var notAsked = Visit("192.168.1.30", scheme: "https");
        await off.InvokeAsync(notAsked);
        await notAsked.Response.StartAsync();
        Assert.False(notAsked.Response.Headers.ContainsKey("Strict-Transport-Security"));
    }

    [Fact]
    public void Proxy_addresses_and_ranges_are_checked_and_matched()
    {
        Assert.Null(ProxyRange.CheckList("127.0.0.1, 10.0.0.0/8\n192.168.1.5;fd00::/8", out var list));
        Assert.Equal(4, list.Count);
        Assert.NotNull(ProxyRange.CheckList("not-an-ip", out _));
        Assert.NotNull(ProxyRange.CheckList("10.0.0.0/33", out _));
        Assert.NotNull(ProxyRange.CheckList("0.0.0.0/0", out _)); // would trust the whole internet

        Assert.True(ProxyRange.TryParse("10.0.0.0/8", out var range));
        Assert.True(range.Contains(IPAddress.Parse("10.200.1.1")));
        Assert.False(range.Contains(IPAddress.Parse("11.0.0.1")));
        Assert.True(range.Contains(IPAddress.Parse("::ffff:10.1.2.3"))); // the same address in IPv6 clothes
        Assert.True(ProxyRange.TryParse("172.16.4.0/22", out var odd));
        Assert.True(odd.Contains(IPAddress.Parse("172.16.7.255")));
        Assert.False(odd.Contains(IPAddress.Parse("172.16.8.0")));
    }

    [Fact]
    public async Task The_page_refuses_unsafe_redirect_hsts_and_proxy_choices_and_keeps_good_ones()
    {
        Host();
        var admin = await SetUpAdminAsync();

        Assert.Contains("Install a certificate first", await PostAsync(admin, "NetSave", ("NetRedirect", "true")));
        Assert.Contains("HSTS needs a certificate browsers trust", await PostAsync(admin, "NetSave", ("NetHsts", "true")));
        Assert.Contains("is not an IP address", await PostAsync(admin, "NetSave", ("NetProxies", "nonsense")));
        Assert.Contains("would let anyone pretend", await PostAsync(admin, "NetSave", ("NetProxies", "0.0.0.0/0")));

        Assert.Contains("Saved", await PostAsync(admin, "NetSave", ("NetProxies", "127.0.0.1\n10.0.0.0/8")));
        var saved = _factory!.Services.GetRequiredService<NetworkSettingsStore>().Current;
        Assert.Equal(["127.0.0.1", "10.0.0.0/8"], saved.TrustedProxies);
        Assert.False(saved.RedirectToHttps);
        Assert.Contains("Changed redirect and proxy settings", await GetAsync(admin, "/Admin/Audit"));
    }
}
