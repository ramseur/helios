// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Helios.Host;
using Helios.Host.Acme;
using Microsoft.AspNetCore.DataProtection;

namespace Helios.Tests.Integration;

/// <summary>Helios's own ACME client, for public IP address certificates, against a strict in-memory stand-in for Let's Encrypt.</summary>
public sealed class HeliosAcmeClientTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-acme-").FullName;
    private readonly AcmeTestServer _server = new();
    private readonly AcmeChallenges _challenges = new();
    private readonly AcmeSettingsStore _store;
    private readonly HeliosAcmeClient _client;

    public HeliosAcmeClientTests()
    {
        _store = new AcmeSettingsStore(_dir, DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_dir, "keys"))));
        _client = new HeliosAcmeClient(_store, _server, AcmeTestServer.Directory);
        _server.ChallengeAnswer = token => _challenges.Find(token); // what Helios's challenge endpoint would serve for that token
    }

    public void Dispose()
    {
        _server.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private Task<AcmeCertificate> Obtain(string address) => _client.ObtainAsync(new AcmeRequest(address, "admin@example.org", UseStaging: false), _challenges, CancellationToken.None);

    [Theory]
    [InlineData("1.2.3.4")]
    [InlineData("2600:1f18::1")]
    public async Task A_public_IP_address_gets_a_short_lived_certificate_that_Helios_can_install_and_serve(string address)
    {
        var issued = await Obtain(address);

        Assert.Equal(["shortlived"], _server.OrderProfiles);
        Assert.Equal([$"ip:{address}"], _server.OrderIdentifiers);

        var certificates = new CertificateStore(_dir, DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_dir, "keys"))));
        Assert.Null(certificates.InstallIssued(issued.ChainPem, issued.KeyPem));
        var info = certificates.Describe()!;
        Assert.Contains(IPAddress.Parse(address).ToString(), info.Names);
        Assert.InRange((info.NotAfter - info.NotBefore).TotalHours, 159, 161);  // about six days
        Assert.True(certificates.Current!.HasPrivateKey);
        Assert.Equal(1, certificates.IntermediateCount);                          // the authority's certificate came with it
        Assert.Null(_challenges.Find("anything"));                                // the challenge answers are cleared afterwards
    }

    [Fact]
    public async Task The_account_key_is_kept_and_reused_and_a_rejected_nonce_is_retried()
    {
        await Obtain("1.2.3.4");
        _server.BadNoncesToSend = 2;
        await Obtain("1.2.3.4");

        Assert.Equal(1, _server.Accounts);    // the same key, so the same account
        Assert.Equal(2, _server.BadNoncesSent);
        Assert.True(File.Exists(Path.Combine(_dir, "acme", "account-own.key")));
        Assert.False(File.Exists(Path.Combine(_dir, "acme", "account.key"))); // the other client's key file is left alone
        Assert.DoesNotContain("PRIVATE KEY", File.ReadAllText(Path.Combine(_dir, "acme", "account-own.key"))); // stored protected, not as plain PEM
    }

    [Fact]
    public async Task When_the_check_of_port_80_fails_the_admin_is_told_what_to_look_at()
    {
        _server.ChallengeAnswer = _ => null; // nothing answered on port 80

        var error = await Assert.ThrowsAsync<AcmeException>(() => Obtain("1.2.3.4"));

        Assert.Contains("connection refused", error.Message);
        Assert.Contains("port 80", error.Message);
    }

    [Fact]
    public async Task A_wrong_answer_to_the_check_is_refused()
    {
        _server.ChallengeAnswer = token => token + ".not-the-right-key";
        var error = await Assert.ThrowsAsync<AcmeException>(() => Obtain("1.2.3.4"));
        Assert.Contains("does not match", error.Message);
    }

    [Fact]
    public async Task An_authority_without_short_lived_certificates_or_one_that_refuses_the_address_is_explained()
    {
        _server.OfferShortLived = false;
        Assert.Contains("short-lived", (await Assert.ThrowsAsync<AcmeException>(() => Obtain("1.2.3.4"))).Message);

        _server.OfferShortLived = true;
        _server.Rejected.Add("1.2.3.4");
        var rejected = await Assert.ThrowsAsync<AcmeException>(() => Obtain("1.2.3.4"));
        Assert.Contains("not public", rejected.Message);
        Assert.Contains("public addresses", rejected.Message);
    }

    [Fact]
    public void The_signing_request_carries_exactly_the_addresses_and_no_common_name_for_an_IP()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var der = HeliosAcmeClient.SigningRequest(["1.2.3.4", "2600:1f18::1"], key);
        var csr = CertificateRequest.LoadSigningRequest(der, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);

        Assert.Equal("", csr.SubjectName.Name);
        var san = csr.CertificateExtensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        Assert.Equal(["1.2.3.4", "2600:1f18::1"], san.EnumerateIPAddresses().Select(a => a.ToString()));
        Assert.Empty(san.EnumerateDnsNames());
    }

    [Fact]
    public void The_key_thumbprint_matches_an_independent_RFC_7638_computation()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(AcmeTestServer.JwkThumbprint(key), HeliosAcmeClient.Thumbprint(key));
    }

    [Theory]
    [InlineData("1.2.3.4", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2600:1f18::1", true)]
    [InlineData("[2600:1f18::1]", true)]
    [InlineData("192.168.1.20", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("172.20.1.1", false)]
    [InlineData("100.64.1.1", false)]      // shared address space (CGNAT): not reachable from the internet
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.3.4", false)]
    [InlineData("203.0.113.5", false)]     // documentation
    [InlineData("::1", false)]
    [InlineData("fd12::1", false)]         // unique local
    [InlineData("fe80::1", false)]         // link-local
    [InlineData("2001:db8::1", false)]     // documentation
    public void Only_public_addresses_are_accepted(string address, bool accepted)
    {
        var problem = AcmeRules.CheckAddress(address, out var cleaned);
        Assert.Equal(accepted, problem is null);
        if (accepted) Assert.Equal(IPAddress.Parse(address.Trim('[', ']')).ToString(), cleaned);
        else Assert.Contains("public", problem);
    }

    [Fact]
    public void A_domain_is_still_checked_as_a_domain_and_a_short_lived_certificate_renews_at_half_its_life()
    {
        Assert.Null(AcmeRules.CheckAddress("Play.Example.com", out var domain));
        Assert.Equal("play.example.com", domain);
        Assert.NotNull(AcmeRules.CheckAddress("host.lan", out _));

        var now = DateTimeOffset.UtcNow;
        CertificateInfo Cert(TimeSpan life, TimeSpan left) => new("CN=x", "CN=y", now + left - life, now + left, "AA", ["x"], false);
        var on = new AcmeSettings { Enabled = true, CertificateIsAutomatic = true };

        Assert.Equal(TimeSpan.FromHours(80), AcmeRules.RenewalWindow(Cert(TimeSpan.FromHours(160), TimeSpan.FromHours(100))));
        Assert.False(AcmeRules.ShouldRenew(on, Cert(TimeSpan.FromHours(160), TimeSpan.FromHours(81)), now)); // a six-day certificate with over half left
        Assert.True(AcmeRules.ShouldRenew(on, Cert(TimeSpan.FromHours(160), TimeSpan.FromHours(79)), now));
        Assert.Equal(TimeSpan.FromDays(30), AcmeRules.RenewalWindow(Cert(TimeSpan.FromDays(90), TimeSpan.FromDays(40))));
        Assert.True(AcmeRules.CloseToExpiry(Cert(TimeSpan.FromHours(160), TimeSpan.FromHours(30)), now));
        Assert.False(AcmeRules.CloseToExpiry(Cert(TimeSpan.FromDays(90), TimeSpan.FromDays(25)), now)); // still renewing normally
        Assert.True(AcmeRules.CloseToExpiry(Cert(TimeSpan.FromDays(90), TimeSpan.FromDays(20)), now));  // a week of failed renewals
    }
}
