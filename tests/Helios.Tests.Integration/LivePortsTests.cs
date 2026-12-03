// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Helios.Host;
using Helios.Host.Acme;
using Helios.Host.Network;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>
/// The HTTPS port, the challenge port and the HTTPS app ports open and close while Helios runs, on a real Kestrel server (not the in-memory test
/// server): no restart after installing or removing a certificate or turning automatic certificates on or off.
/// </summary>
public sealed class LivePortsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-live-").FullName;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly int _http = FreePort(), _https = FreePort(), _acme = FreePort(), _app = FreePort();

    public LivePortsTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Helios:DatabasePath", Path.Combine(_dir, "data", "helios.db"));
            b.UseSetting("Helios:ProvidersPath", Path.Combine(_dir, "providers"));
            b.UseSetting("urls", $"http://127.0.0.1:{_http}");
            b.UseSetting("Helios:HttpsPort", _https.ToString());
            b.UseSetting("Helios:AcmePort", _acme.ToString());
            b.UseSetting("Helios:DefaultAppPorts", "none");
            b.UseSetting("Helios:DefaultHttpsAppPorts", $"{_app}-{_app}");
            // never this computer's real IPv6 address: turning automatic certificates on would open port 80 on it
            b.ConfigureTestServices(s => s.AddSingleton<IPublicAddresses>(new NoIpv6()));
        });
        _factory.UseKestrel();
        _factory.StartServer();
    }

    private sealed class NoIpv6 : IPublicAddresses { public IPAddress? Ipv6() => null; public IPAddress? LanIpv4() => null; }

    public void Dispose()
    {
        _factory.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private static async Task<bool> ListeningAsync(int port)
    {
        for (var i = 0; i < 30; i++) // Kestrel binds a reloaded endpoint a moment after the change
        {
            try { using var client = new TcpClient(); await client.ConnectAsync(IPAddress.Loopback, port); return true; }
            catch (SocketException) { await Task.Delay(100); }
        }
        return false;
    }

    private static async Task<bool> ClosedAsync(int port)
    {
        for (var i = 0; i < 30; i++)
        {
            try { using var client = new TcpClient(); await client.ConnectAsync(IPAddress.Loopback, port); await Task.Delay(100); }
            catch (SocketException) { return true; }
        }
        return false;
    }

    /// <summary>
    /// The subject of the certificate a port presents. The subject, not the thumbprint, because antivirus that inspects secure connections on this
    /// computer (Norton does, even to localhost) re-signs the certificate with its own authority but copies the subject; other devices never see that.
    /// </summary>
    private static async Task<string?> ServedSubjectAsync(int port)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        string? seen = null;
        using var tls = new SslStream(client.GetStream(), false, (_, cert, _, _) => { seen = cert?.Subject; return true; });
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" });
        return seen;
    }

    private static byte[] SelfSignedPfx(string subject = "CN=localhost")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return certificate.Export(X509ContentType.Pfx, "pw");
    }

    [Fact]
    public async Task Installing_and_removing_a_certificate_opens_and_closes_the_secure_ports_with_no_restart()
    {
        var services = _factory.Services;
        var store = services.GetRequiredService<CertificateStore>();
        var live = services.GetRequiredService<LivePorts>();

        Assert.True(await ListeningAsync(_http));            // Helios itself is up on real Kestrel
        Assert.True(await ClosedAsync(_https));              // no certificate: no secure port
        Assert.True(await ClosedAsync(_app));

        var subject = $"CN=helios-live-test-{Guid.NewGuid():N}"; // unique, so the port can only be showing this certificate
        Assert.Null(store.Install(SelfSignedPfx(subject), null, "pw"));
        await live.RefreshAsync();
        Assert.True(await ListeningAsync(_https));
        Assert.True(await ListeningAsync(_app));
        Assert.True(services.GetRequiredService<HttpsOptions>().Listening);
        Assert.Equal(subject, await ServedSubjectAsync(_https)); // the installed certificate, chosen per connection
        Assert.Equal(subject, await ServedSubjectAsync(_app));   // the app port is secured by Helios too

        store.Remove();
        await live.RefreshAsync();
        Assert.True(await ClosedAsync(_https));
        Assert.True(await ClosedAsync(_app));
        Assert.False(services.GetRequiredService<HttpsOptions>().Listening);
    }

    /// <summary>What a browser negotiates (ALPN) with a secure port, and an actual request over it.</summary>
    [Fact]
    public async Task The_secure_ports_offer_http2_so_big_downloads_and_many_small_reads_share_one_connection()
    {
        var services = _factory.Services;
        Assert.Null(services.GetRequiredService<CertificateStore>().Install(SelfSignedPfx(), null, "pw"));
        await services.GetRequiredService<LivePorts>().RefreshAsync();

        foreach (var port in new[] { _https, _app })
        {
            Assert.True(await ListeningAsync(port));

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11],
            });
            Assert.Equal(SslApplicationProtocol.Http2, tls.NegotiatedApplicationProtocol);   // a browser asking for h2 gets it

            using var http = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://localhost:{port}/api/health") { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            using var response = await http.SendAsync(request);
            Assert.Equal(HttpVersion.Version20, response.Version);                           // and a request really goes over it
        }
    }

    [Fact]
    public async Task Turning_automatic_certificates_on_and_off_opens_and_closes_the_challenge_port()
    {
        var services = _factory.Services;
        var settings = services.GetRequiredService<AcmeSettingsStore>();
        var live = services.GetRequiredService<LivePorts>();
        Assert.True(await ClosedAsync(_acme));

        settings.Update(s => s.Enabled = true);
        await live.RefreshAsync();
        Assert.True(await ListeningAsync(_acme));
        Assert.True(services.GetRequiredService<AcmeOptions>().Listening);

        settings.Update(s => s.Enabled = false);
        await live.RefreshAsync();
        Assert.True(await ClosedAsync(_acme));
    }

    [Fact]
    public async Task A_port_another_program_holds_is_skipped_and_reported_not_fatal()
    {
        var services = _factory.Services;
        var live = services.GetRequiredService<LivePorts>();
        using var other = new TcpListener(IPAddress.Any, _https);
        other.Start(); // something else takes the HTTPS port

        Assert.Null(services.GetRequiredService<CertificateStore>().Install(SelfSignedPfx(), null, "pw"));
        await live.RefreshAsync();

        Assert.Contains(_https, live.Skipped);
        Assert.False(services.GetRequiredService<HttpsOptions>().Listening);
        Assert.True(await ListeningAsync(_app));  // the rest still opens
        Assert.True(await ListeningAsync(_http)); // and Helios keeps running
    }
}
