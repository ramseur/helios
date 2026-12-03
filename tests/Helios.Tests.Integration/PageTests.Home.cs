// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Helios.Host;
using Microsoft.AspNetCore.DataProtection;
using Helios.Host.Network;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>The home network certificate: an authority of Helios's own, limited to private addresses and local names.</summary>
public sealed partial class PageTests
{
    private static bool Trusted(X509Certificate2 server, X509Certificate2 authority, out X509ChainStatusFlags problems)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(authority);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        var ok = chain.Build(server);
        problems = chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, s) => all | s.Status);
        return ok;
    }

    [Fact]
    public async Task The_home_authority_vouches_for_private_names_and_addresses_and_for_nothing_public()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var created = await PostAsync(admin, "HomeCreate", ("HomeNames", "gaming-pc\n192.168.1.20\nlocalhost"));
        Assert.Contains("Certificate made and installed", created);

        var store = _factory!.Services.GetRequiredService<CertificateStore>();
        Assert.Equal(["192.168.1.20", "gaming-pc", "localhost"], store.Describe()!.Names.Order().ToList());
        var authority = X509Certificate2.CreateFromPem(_factory.Services.GetRequiredService<HomeCertificateService>().AuthorityPem()!);

        // The server certificate is trusted by a device that has installed the authority.
        Assert.True(Trusted(store.Current!, authority, out var problems), problems.ToString());

        // The authority itself cannot be used to sign a public name: a certificate it signs for one is not trusted, whatever Helios would do.
        using var rogueKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var rogueRequest = new CertificateRequest("CN=bank.example.com", rogueKey, System.Security.Cryptography.HashAlgorithmName.SHA256);
        var alt = new SubjectAlternativeNameBuilder();
        alt.AddDnsName("bank.example.com");
        rogueRequest.CertificateExtensions.Add(alt.Build());
        rogueRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1")], true));
        // (the test signs it with the authority's own key, which only this host holds, to prove the constraint rather than Helios's checks)
        var authorityWithKey = LoadAuthorityWithKey();
        using var rogue = rogueRequest.Create(authorityWithKey, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30), [1, 2, 3, 4]);
        Assert.False(Trusted(rogue, authority, out var rogueProblems));
        Assert.True(rogueProblems.HasFlag(X509ChainStatusFlags.HasNotPermittedNameConstraint) || rogueProblems.HasFlag(X509ChainStatusFlags.InvalidNameConstraints) || rogueProblems.HasFlag(X509ChainStatusFlags.HasExcludedNameConstraint), rogueProblems.ToString());
    }

    private X509Certificate2 LoadAuthorityWithKey()
    {
        // Reads the same protected files Helios wrote, the way Helios does.
        var protector = _factory!.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>().CreateProtector("Helios.HomeAuthority");
        var folder = Path.Combine(_dir, "data", "certs");
        var password = protector.Unprotect(File.ReadAllText(Path.Combine(folder, "home-authority.pass")));
        return X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(folder, "home-authority.pfx"), password);
    }

    [Fact]
    public async Task The_authority_file_can_be_downloaded_without_its_key_and_names_outside_its_limits_are_refused()
    {
        Host();
        var admin = await SetUpAdminAsync();
        Assert.Contains("Certificate made and installed", await PostAsync(admin, "HomeCreate", ("HomeNames", "gaming-pc\n192.168.1.20")));

        var download = await admin.GetAsync($"{SecurePage}?handler=HomeDownload");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("helios-home-authority.crt", download.Content.Headers.ContentDisposition!.FileName);
        var pem = await download.Content.ReadAsStringAsync();
        Assert.Contains("BEGIN CERTIFICATE", pem);
        Assert.DoesNotContain("PRIVATE KEY", pem);

        var page = await GetAsync(admin, SecurePage);
        Assert.Contains("Fingerprint (SHA-256)", page);
        Assert.Contains("renews itself", page);

        Assert.Contains("is outside what this authority is limited to", await PostAsync(admin, "HomeCreate", ("HomeNames", "www.google.com")));
        Assert.Contains("is not a private network address", await PostAsync(admin, "HomeCreate", ("HomeNames", "8.8.8.8")));
        Assert.Contains("Enter at least one name", await PostAsync(admin, "HomeCreate", ("HomeNames", " ")));

        // A name the admin allowed when the authority was made is fine.
        var (_, factory) = (0, _factory!);
        var home = factory.Services.GetRequiredService<HomeCertificateService>();
        Assert.Null(home.Issue(["gaming-pc.lan", "gaming-pc"]));
    }

    [Fact]
    public async Task Uploading_a_certificate_stops_the_home_certificate_renewing_and_the_authority_can_be_deleted()
    {
        Host();
        var admin = await SetUpAdminAsync();
        await PostAsync(admin, "HomeCreate", ("HomeNames", "gaming-pc"));
        var network = _factory!.Services.GetRequiredService<NetworkSettingsStore>();
        Assert.True(network.Current.HomeCertificateInUse);

        var home = _factory.Services.GetRequiredService<HomeCertificateService>();
        Assert.Null(await home.RenewIfDueAsync()); // a fresh certificate has nothing to renew

        await UploadAsync(admin, MakePfx(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90), "pw"), "pw");
        Assert.False(network.Current.HomeCertificateInUse);

        var reset = await PostAsync(admin, "HomeReset");
        Assert.Contains("The authority is deleted", reset);
        Assert.Null(home.Describe());
        Assert.False(File.Exists(Path.Combine(_dir, "data", "certs", "home-authority.pfx")));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{SecurePage}?handler=HomeDownload")).StatusCode);
    }

    [Fact]
    public void Private_address_ranges_are_recognised()
    {
        foreach (var yes in new[] { "192.168.1.20", "10.1.2.3", "172.16.0.9", "172.31.255.1", "127.0.0.1", "169.254.1.1", "::1", "fd12::5", "fe80::1", "::ffff:192.168.0.4" })
            Assert.True(HomeCertificateService.IsAllowedAddress(IPAddress.Parse(yes)), yes);
        foreach (var no in new[] { "8.8.8.8", "172.32.0.1", "172.15.0.1", "11.0.0.1", "2001:4860:4860::8888" })
            Assert.False(HomeCertificateService.IsAllowedAddress(IPAddress.Parse(no)), no);
    }
}
