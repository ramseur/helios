// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Helios.Host;
using Helios.Host.Acme;
using Helios.Host.Library;
using Helios.Host.Network;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Helios.Tests.Integration;

/// <summary>
/// The app address chosen by Helios itself, with no <c>Helios:AppHost</c>: another address on the certificate (this computer's public IPv6 address) when
/// there is one, with the portal's own host on the app's own port as the second choice; and on a shared host, opening an app keeps the person signed in.
/// </summary>
public sealed partial class PageTests
{
    [GeneratedRegex("""<iframe[^>]*\sdata-src-fallback="([^"]*)""")]
    private static partial Regex FrameFallback();

    /// <summary>Says a port is open only on hosts the test chooses (the shared probe looks at the port alone).</summary>
    private sealed class HostProbe(Func<string, bool> open) : IPortProbe
    {
        public Task<bool> IsListeningAsync(string host, int port, CancellationToken ct) => Task.FromResult(open(host));
    }

    /// <summary>A browser that uses Helios at <paramref name="address"/>, set up as the first admin there.</summary>
    private async Task<HttpClient> AdminAtAsync(string address)
    {
        var browser = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri(address) });
        _disposables.Add(browser);
        var response = await SubmitAsync(browser, "/Setup", "/Setup",
            ("Input.UserName", "admin"), ("Input.Password", AdminPassword), ("Input.ConfirmPassword", AdminPassword), ("Input.AcceptTerms", "true"));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return browser;
    }

    private static byte[] AddressCertificate(params string[] addresses)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=helios-test", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        foreach (var a in addresses) names.AddIpAddress(IPAddress.Parse(a));
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(6));
        return certificate.Export(X509ContentType.Pfx, "pw");
    }

    private static bool ClearsTheSignIn(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.Contains("helios.session=;", StringComparison.Ordinal));

    [Fact]
    public async Task Over_https_at_a_public_address_an_app_gets_the_ipv6_address_on_the_certificate_with_the_shared_address_as_second_choice()
    {
        var apps = LibraryHost(Listening(_ => true));
        var admin = await AdminAtAsync("https://1.2.3.4:5443");
        Assert.Null(_factory!.Services.GetRequiredService<CertificateStore>().Install(AddressCertificate("1.2.3.4", "2600:1f18::1"), null, "pw"));
        await SavePortsAsync(admin, "", "6200-6201");
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        await OpenAppAsync(admin, id);

        var launch = await admin.GetAsync("/Launch");
        var html = await launch.Content.ReadAsStringAsync();
        var frame = WebUtility.HtmlDecode(FrameSource().Match(html).Groups[1].Value);
        var fallback = WebUtility.HtmlDecode(FrameFallback().Match(html).Groups[1].Value);
        Assert.StartsWith("https://[2600:1f18::1]:6200/t/", frame);    // an address of its own, apart from the sign-in
        Assert.StartsWith("https://1.2.3.4:6200/t/", fallback);         // if the device can't reach it: the same app on the shared address
        Assert.Contains("frame-src https://[2600:1f18::1]:6200 https://1.2.3.4:6200;", string.Join(' ', launch.Headers.GetValues("Content-Security-Policy")));

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(frame)).StatusCode);
        var shared = await admin.GetAsync(fallback);                    // the browser sends the portal's sign-in here too: ports don't count for cookies
        Assert.Equal(HttpStatusCode.OK, shared.StatusCode);
        Assert.False(ClearsTheSignIn(shared));                          // so it is left alone, or opening the app would sign the person out
        await GetAsync(admin, "/");                               // still signed in
    }

    [Fact]
    public async Task When_this_computer_cannot_reach_the_ipv6_address_the_app_opens_on_the_shared_address_straight_away()
    {
        var apps = LibraryHost(s => { s.RemoveAll<IPortProbe>(); s.AddSingleton<IPortProbe>(new HostProbe(host => !host.Contains(':'))); });
        var admin = await AdminAtAsync("https://1.2.3.4:5443");
        Assert.Null(_factory!.Services.GetRequiredService<CertificateStore>().Install(AddressCertificate("1.2.3.4", "2600:1f18::1"), null, "pw"));
        await SavePortsAsync(admin, "", "6200-6201");
        await OpenAppAsync(admin, await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle")));

        var html = await GetAsync(admin, "/Launch");
        Assert.StartsWith("https://1.2.3.4:6200/t/", WebUtility.HtmlDecode(FrameSource().Match(html).Groups[1].Value));
        Assert.Equal("", FrameFallback().Match(html).Groups[1].Value);
    }

    [Fact]
    public async Task On_a_network_address_with_no_app_host_each_app_shares_the_host_on_its_own_port_and_the_person_stays_signed_in()
    {
        var apps = LibraryHost(Listening(_ => true));
        var admin = await AdminAtAsync("http://192.168.1.5:5171");
        await SavePortsAsync(admin, "5200-5201");
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"))));
        Assert.StartsWith("http://192.168.1.5:5200/t/", frame);          // before, this needed Helios:AppHost

        var file = await admin.GetAsync(frame);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.False(ClearsTheSignIn(file));
        await GetAsync(admin, "/");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("http://192.168.1.5:5200/Player")).StatusCode); // the app's port serves the app and nothing else
    }

    [Fact]
    public async Task For_a_public_ipv4_address_the_computers_ipv6_address_goes_on_the_certificate_too_and_is_left_off_if_it_cannot_be_checked()
    {
        var (fake, _) = AcmeHost();
        var admin = await SetUpAdminAsync();
        await PostAsync(admin, "AutoSave", ("AutoDomain", "1.2.3.4"), ("AutoTerms", "true"));
        // As LivePorts sets it when this computer has a public IPv6 address and port 80 is free (it reads the real machine, so the test sets it).
        _factory!.Services.GetRequiredService<AcmeOptions>().Ipv6 = IPAddress.Parse("2600:1f18::1");

        fake.Respond = _ => Issued("1.2.3.4", 6);
        Assert.Contains("Certificate installed for 1.2.3.4 and 2600:1f18::1", WebUtility.HtmlDecode(await PostAsync(admin, "AutoGet")));
        Assert.Equal(["1.2.3.4", "2600:1f18::1"], fake.Last!.Names);

        // A router that blocks incoming IPv6: Let's Encrypt can't check that address, so the certificate is asked for again without it.
        fake.Respond = _ => fake.Last!.Also is { Count: > 0 } ? throw new AcmeException("The check could not reach 2600:1f18::1.") : Issued("1.2.3.4", 6);
        var calls = fake.Calls;
        _factory.Services.GetRequiredService<AcmeOptions>().Ipv6 = IPAddress.Parse("2600:1f18::1"); // installing re-read the ports, which found none here
        var renewed = WebUtility.HtmlDecode(await PostAsync(admin, "AutoGet"));
        Assert.Contains("Certificate installed for 1.2.3.4,", renewed);
        Assert.Contains("could not be added (The check could not reach 2600:1f18::1), so apps share 1.2.3.4 on their own ports", renewed);
        Assert.Equal(calls + 2, fake.Calls);
        Assert.Equal(["1.2.3.4"], fake.Last!.Names);
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Got an HTTPS certificate from Let's Encrypt" && e.Details!.Contains("could not be added"));
    }

    [Fact]
    public void The_ipv6_check_port_answers_only_on_that_address_and_tunnels_are_never_used()
    {
        var options = new AcmeOptions(5080) { Ipv6 = IPAddress.Parse("2600:1f18::1") };
        ConnectionInfo On(string address, int port) { var c = new DefaultHttpContext().Connection; c.LocalIpAddress = IPAddress.Parse(address); c.LocalPort = port; return c; }
        Assert.True(options.IsChallengePort(On("2600:1f18::1", 80)));
        Assert.True(options.IsChallengePort(On("10.0.0.2", 5080)));
        Assert.False(options.IsChallengePort(On("10.0.0.2", 80)));       // port 80 on another address is not Helios's
        Assert.False(new AcmeOptions(5080).IsChallengePort(On("2600:1f18::1", 80)));

        Assert.True(SystemPublicAddresses.IsUsable(IPAddress.Parse("2600:1f18::1")));
        Assert.False(SystemPublicAddresses.IsUsable(IPAddress.Parse("2001:0:53aa:64c::1")));  // Teredo
        Assert.False(SystemPublicAddresses.IsUsable(IPAddress.Parse("2002:c000:204::1")));    // 6to4
        Assert.False(SystemPublicAddresses.IsUsable(IPAddress.Parse("fd12::5")));             // private
        Assert.False(SystemPublicAddresses.IsUsable(IPAddress.Parse("1.2.3.4")));             // not IPv6
    }
}
