// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Helios.Host;
using Helios.Host.Acme;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Helios.Tests.Integration;

/// <summary>Automatic HTTPS certificates: the admin page, the challenge answer, and renewal, with a fake certificate authority.</summary>
public sealed partial class PageTests
{
    private sealed class FakeAcme : IAcmeClient
    {
        public int Calls;
        public AcmeRequest? Last;
        public Func<AcmeChallenges, AcmeCertificate>? Respond;

        public Task<AcmeCertificate> ObtainAsync(AcmeRequest request, AcmeChallenges challenges, CancellationToken ct)
        {
            Calls++;
            Last = request;
            return Task.FromResult(Respond!(challenges));
        }
    }

    /// <summary>A certificate for <paramref name="domain"/> signed by a throwaway authority, as the PEM chain (leaf first) and key a real authority hands back.</summary>
    private static AcmeCertificate Issued(string domain, int daysValid)
    {
        using var ca = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caRequest = new CertificateRequest("CN=Fake Authority", ca, HashAlgorithmName.SHA256);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var root = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(3650));

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={domain}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(domain);
        request.CertificateExtensions.Add(names.Build());
        using var leaf = request.Create(root, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(daysValid), RandomNumberGenerator.GetBytes(8));
        return new AcmeCertificate(leaf.ExportCertificatePem() + "\n" + root.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
    }

    private (FakeAcme Fake, Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory) AcmeHost(bool listening = true)
    {
        var fake = new FakeAcme();
        var factory = Host(configure: s =>
        {
            s.RemoveAll<IAcmeClient>();
            s.AddSingleton<IAcmeClient>(fake);
            s.RemoveAll<AcmeOptions>();
            s.AddSingleton(new AcmeOptions(5080, listening));
        });
        return (fake, factory);
    }

    private static async Task<string> PostAsync(HttpClient admin, string handler, params (string Name, string Value)[] fields) =>
        await (await SubmitAsync(admin, SecurePage, $"{SecurePage}?handler={handler}", fields)).Content.ReadAsStringAsync();

    [Fact]
    public async Task Automatic_certificates_need_a_real_domain_and_agreement_to_the_terms()
    {
        AcmeHost(listening: false);
        var admin = await SetUpAdminAsync();

        Assert.Contains("public domain name", await PostAsync(admin, "AutoSave", ("AutoDomain", "192.168.1.5"), ("AutoTerms", "true")));
        Assert.Contains("without https://", await PostAsync(admin, "AutoSave", ("AutoDomain", "https://play.example.com"), ("AutoTerms", "true")));
        Assert.Contains("only issues certificates for public domain names", await PostAsync(admin, "AutoSave", ("AutoDomain", "box.local"), ("AutoTerms", "true")));
        Assert.Contains("isn&#x27;t an email address".Replace("isn&#x27;t", "doesn&#x27;t look like"), await PostAsync(admin, "AutoSave", ("AutoDomain", "play.example.com"), ("AutoEmail", "nope"), ("AutoTerms", "true")));
        Assert.Contains("agree to the Let", await PostAsync(admin, "AutoSave", ("AutoDomain", "play.example.com")));

        var saved = await PostAsync(admin, "AutoSave", ("AutoDomain", " Play.Example.com. "), ("AutoEmail", "me@example.com"), ("AutoTerms", "true"), ("AutoTest", "true"));
        Assert.Contains("port 5080, then press Get certificate", saved); // the challenge port opened at once: no restart
        Assert.DoesNotContain("Restart Helios", saved);
        Assert.True(_factory!.Services.GetRequiredService<AcmeOptions>().Listening);
        var settings = _factory!.Services.GetRequiredService<AcmeSettingsStore>().Read();
        Assert.True(settings.Enabled);
        Assert.Equal("play.example.com", settings.Domain);
        Assert.True(settings.UseStaging);

    }

    [Fact]
    public async Task A_certificate_from_the_authority_is_installed_with_its_chain_and_kept_for_renewal()
    {
        var (fake, factory) = AcmeHost();
        fake.Respond = _ => Issued("play.example.com", 90);
        var admin = await SetUpAdminAsync();
        await PostAsync(admin, "AutoSave", ("AutoDomain", "play.example.com"), ("AutoEmail", "me@example.com"), ("AutoTerms", "true"));

        var html = await PostAsync(admin, "AutoGet");
        Assert.Contains("Certificate installed for play.example.com", html);
        Assert.Contains("It renews itself", html);
        Assert.Equal(("play.example.com", "me@example.com", false), (fake.Last!.Domain, fake.Last.Email, fake.Last.UseStaging));

        var store = factory.Services.GetRequiredService<CertificateStore>();
        Assert.Contains("play.example.com", store.Describe()!.Names);
        Assert.Equal(1, store.IntermediateCount); // the issuing authority's certificate was saved with the server's own
        Assert.Equal(store.ChainAssembled, store.Context is not null); // and the chain is assembled for the handshake where this computer can, or the certificate is sent alone
        Assert.True(factory.Services.GetRequiredService<AcmeSettingsStore>().Read().CertificateIsAutomatic);
        Assert.Contains("Got an HTTPS certificate from Let", await GetAsync(admin, "/Admin/Audit"));
        Assert.Contains("From Let", await GetAsync(admin, SecurePage));

        // Uploading a certificate by hand takes renewal over: the admin renews that one.
        await UploadAsync(admin, MakePfx(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90), "pw"), "pw");
        Assert.False(factory.Services.GetRequiredService<AcmeSettingsStore>().Read().CertificateIsAutomatic);
    }

    [Fact]
    public async Task When_the_authority_cannot_check_the_domain_the_page_says_why_and_nothing_is_installed()
    {
        var (fake, factory) = AcmeHost();
        fake.Respond = _ => throw new AcmeException("Let's Encrypt said: Timeout during connect. Check that port 80 is forwarded.");
        var admin = await SetUpAdminAsync();
        await PostAsync(admin, "AutoSave", ("AutoDomain", "play.example.com"), ("AutoTerms", "true"));

        var html = await PostAsync(admin, "AutoGet");
        Assert.Contains("Timeout during connect", html);
        Assert.Null(factory.Services.GetRequiredService<CertificateStore>().Current);
        var settings = factory.Services.GetRequiredService<AcmeSettingsStore>().Read();
        Assert.Equal(false, settings.LastAttemptOk);
        Assert.Contains("Could not get an HTTPS certificate", await GetAsync(admin, "/Admin/Audit"));

        var off = await PostAsync(admin, "AutoOff");
        Assert.Contains("Automatic certificates are off", off);
        Assert.False(factory.Services.GetRequiredService<AcmeSettingsStore>().Read().Enabled);
    }

    [Fact]
    public async Task The_challenge_answer_is_public_but_only_for_a_token_being_waited_on()
    {
        var (_, factory) = AcmeHost();
        var challenges = factory.Services.GetRequiredService<AcmeChallenges>();
        challenges.Publish("abcdefgh12345678", "abcdefgh12345678.thumbprint");
        var visitor = Browser(); // not signed in, like the authority

        var found = await visitor.GetAsync("/.well-known/acme-challenge/abcdefgh12345678");
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        Assert.Equal("abcdefgh12345678.thumbprint", await found.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/.well-known/acme-challenge/someothertoken1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/.well-known/acme-challenge/..%2f..%2fetc")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.PostAsync("/.well-known/acme-challenge/abcdefgh12345678", new StringContent(""))).StatusCode);

        challenges.Clear();
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/.well-known/acme-challenge/abcdefgh12345678")).StatusCode);
    }

    [Fact]
    public async Task The_challenge_port_serves_nothing_but_the_challenge()
    {
        var challenges = new AcmeChallenges();
        var reached = false;
        var middleware = new AcmeChallengeMiddleware(_ => { reached = true; return Task.CompletedTask; }, challenges, new AcmeOptions(5080, true));

        var onChallengePort = new DefaultHttpContext();
        onChallengePort.Connection.LocalPort = 5080;
        onChallengePort.Request.Path = "/Login";
        await middleware.InvokeAsync(onChallengePort);
        Assert.Equal(404, onChallengePort.Response.StatusCode);
        Assert.False(reached);

        var elsewhere = new DefaultHttpContext();
        elsewhere.Connection.LocalPort = 5000;
        elsewhere.Request.Path = "/Login";
        await middleware.InvokeAsync(elsewhere);
        Assert.True(reached);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_certificate_close_to_expiring_is_renewed_but_not_one_with_time_left_or_one_the_admin_uploaded()
    {
        var (fake, factory) = AcmeHost();
        fake.Respond = _ => Issued("play.example.com", 90);
        var admin = await SetUpAdminAsync();
        var settings = factory.Services.GetRequiredService<AcmeSettingsStore>();
        var store = factory.Services.GetRequiredService<CertificateStore>();
        var renewal = new AcmeRenewalService(factory.Services.GetRequiredService<AcmeService>(), settings, store, factory.Services.GetRequiredService<Helios.Host.Network.HomeCertificateService>(), factory.Services.GetRequiredService<Helios.Host.Audit.AuditLog>(), TimeProvider.System, NullLogger<AcmeRenewalService>.Instance);

        await PostAsync(admin, "AutoSave", ("AutoDomain", "play.example.com"), ("AutoTerms", "true"));
        var soon = Issued("play.example.com", 10);
        Assert.Null(store.InstallIssued(soon.ChainPem, soon.KeyPem));

        await renewal.CheckAsync(CancellationToken.None);
        Assert.Equal(0, fake.Calls); // not an automatic certificate yet (it was installed another way)

        settings.Update(s => s.CertificateIsAutomatic = true);
        await renewal.CheckAsync(CancellationToken.None);
        Assert.Equal(1, fake.Calls);
        Assert.True(store.Describe()!.NotAfter > DateTimeOffset.UtcNow.AddDays(80)); // the new one is installed

        await renewal.CheckAsync(CancellationToken.None);
        Assert.Equal(1, fake.Calls); // plenty of time left now
    }

    [Fact]
    public async Task A_public_IP_address_is_accepted_on_the_page_and_a_private_one_is_refused()
    {
        var (fake, _) = AcmeHost();
        fake.Respond = _ => Issued("1.2.3.4", 6);
        var admin = await SetUpAdminAsync();
        Assert.Contains("This network's public IP address", WebUtility.HtmlDecode(await GetAsync(admin, SecurePage))); // the public IP address comes first

        Assert.Contains("private or local address", await PostAsync(admin, "AutoSave", ("AutoDomain", "192.168.1.20"), ("AutoTerms", "true")));
        Assert.Contains("private or local address", await PostAsync(admin, "AutoSave", ("AutoDomain", "100.64.0.9"), ("AutoTerms", "true")));
        await PostAsync(admin, "AutoSave", ("AutoDomain", " 1.2.3.4 "), ("AutoTerms", "true"));
        Assert.Equal("1.2.3.4", _factory!.Services.GetRequiredService<AcmeSettingsStore>().Read().Domain);

        Assert.Contains("Certificate installed for 1.2.3.4", await PostAsync(admin, "AutoGet"));
        Assert.Equal("1.2.3.4", fake.Last!.Domain);
        Assert.Contains("Next renewal", await GetAsync(admin, SecurePage)); // the admin sees when it will renew
    }

    [Fact]
    public async Task Every_renewal_is_reported_to_the_admin_and_a_failing_one_close_to_expiry_warns_twice_a_day_not_every_check()
    {
        var (fake, factory) = AcmeHost();
        var admin = await SetUpAdminAsync();
        var settings = factory.Services.GetRequiredService<AcmeSettingsStore>();
        var store = factory.Services.GetRequiredService<CertificateStore>();
        var renewal = new AcmeRenewalService(factory.Services.GetRequiredService<AcmeService>(), settings, store, factory.Services.GetRequiredService<Helios.Host.Network.HomeCertificateService>(), factory.Services.GetRequiredService<Helios.Host.Audit.AuditLog>(), TimeProvider.System, NullLogger<AcmeRenewalService>.Instance);
        await PostAsync(admin, "AutoSave", ("AutoDomain", "play.example.com"), ("AutoTerms", "true"));

        // A certificate near the end of its life is renewed, and the renewal is recorded with when the next one will be.
        var old = Issued("play.example.com", 20); // a normal certificate with 20 days left: inside the 30-day renewal window
        Assert.Null(store.InstallIssued(old.ChainPem, old.KeyPem));
        settings.Update(s => s.CertificateIsAutomatic = true);
        fake.Respond = _ => Issued("play.example.com", 90);
        await renewal.CheckAsync(CancellationToken.None);
        var renewed = (await AuditEntriesAsync()).Single(e => e.Action == "Renewed the HTTPS certificate");
        Assert.Equal(Helios.Domain.AuditTones.Ok, renewed.Tone);
        Assert.Contains("next renewal around", renewed.Details);

        // Now renewing fails while the certificate is about to expire: the admin is warned once (Needs attention), not on every check.
        var expiring = Issued("play.example.com", 1);
        Assert.Null(store.InstallIssued(expiring.ChainPem, expiring.KeyPem));
        fake.Respond = _ => throw new AcmeException("Port 80 did not answer.");
        await renewal.CheckAsync(CancellationToken.None);
        settings.Update(s => s.LastAttemptAt = DateTimeOffset.UtcNow.AddHours(-7)); // the next check is due again
        await renewal.CheckAsync(CancellationToken.None);

        var entries = await AuditEntriesAsync();
        Assert.Equal(2, entries.Count(e => e.Action == "Could not get an HTTPS certificate"));
        var warning = entries.Single(e => e.Action == "The HTTPS certificate is about to expire");
        Assert.Equal(Helios.Domain.AuditTones.Bad, warning.Tone);
        Assert.Contains("Port 80 did not answer.", warning.Details);
        Assert.Contains("The HTTPS certificate is about to expire", await GetAsync(admin, "/Admin/Audit?outcome=attention"));
    }

    [Fact]
    public void Domain_and_renewal_rules()
    {
        Assert.Null(AcmeRules.CheckDomain("Play.Example.com.", out var domain));
        Assert.Equal("play.example.com", domain);
        foreach (var bad in new[] { "", "localhost", "10.0.0.1", "play", "*.example.com", "a b.example.com", "http://x.example.com", "x.example.com:8080", "host.home" })
            Assert.NotNull(AcmeRules.CheckDomain(bad, out _));

        var now = DateTimeOffset.UtcNow;
        CertificateInfo Cert(int days) => new("CN=x", "CN=y", now.AddDays(-60), now.AddDays(days), "AA", ["x"], false);
        var on = new AcmeSettings { Enabled = true, CertificateIsAutomatic = true };
        Assert.True(AcmeRules.ShouldRenew(on, Cert(29), now));
        Assert.False(AcmeRules.ShouldRenew(on, Cert(31), now));
        Assert.False(AcmeRules.ShouldRenew(on, null, now));
        Assert.False(AcmeRules.ShouldRenew(new AcmeSettings { Enabled = true }, Cert(5), now));
        Assert.False(AcmeRules.ShouldRenew(new AcmeSettings { CertificateIsAutomatic = true }, Cert(5), now));
    }
}
