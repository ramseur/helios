// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>Admin > Security: installing the HTTPS certificate from the page.</summary>
public sealed partial class PageTests
{
    private const string SecurePage = "/Admin/Secure";

    private static byte[] MakePfx(DateTimeOffset notBefore, DateTimeOffset notAfter, string password)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=helios.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("helios.test");
        request.CertificateExtensions.Add(names.Build());
        using var cert = request.CreateSelfSigned(notBefore, notAfter);
        return cert.Export(X509ContentType.Pfx, password);
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient browser, byte[]? file, string password)
    {
        var html = await GetAsync(browser, SecurePage);
        var token = System.Net.WebUtility.HtmlDecode(TokenPattern().Match(html).Groups[1].Value);
        var form = new MultipartFormDataContent { { new StringContent(token), "__RequestVerificationToken" }, { new StringContent(password), "Password" } };
        if (file is not null) form.Add(new ByteArrayContent(file), "Certificate", "cert.pfx");
        return await browser.PostAsync($"{SecurePage}?handler=Upload", form);
    }

    [Fact]
    public async Task An_admin_installs_a_certificate_from_the_page_and_it_is_kept_without_its_upload_password()
    {
        var admin = await SetUpAdminAsync();
        Assert.Contains("Off: no certificate is installed", await GetAsync(admin, SecurePage));

        var response = await UploadAsync(admin, MakePfx(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90), "upload-pw"), "upload-pw");
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Certificate installed", html);
        Assert.Contains("It is already in use", html); // the secure port opened at once: no restart
        Assert.DoesNotContain("Restart Helios", html);
        Assert.Contains("helios.test", html);
        Assert.Contains("self-signed", html);
        Assert.Contains("In date", html);

        Assert.True(File.Exists(Path.Combine(_dir, "data", "certs", "https.pfx")));
        Assert.NotNull(_factory!.Services.GetRequiredService<Helios.Host.CertificateStore>().Current);
        Assert.Contains("Installed an HTTPS certificate", await GetAsync(admin, "/Admin/Audit"));
        Assert.Contains(">On<", await GetAsync(admin, "/Admin")); // the Admin tile shows it

        var removed = await SubmitAsync(admin, SecurePage, $"{SecurePage}?handler=Remove");
        Assert.Contains("Certificate removed", await removed.Content.ReadAsStringAsync());
        Assert.False(File.Exists(Path.Combine(_dir, "data", "certs", "https.pfx")));
    }

    [Fact]
    public async Task A_certificate_that_is_expired_wrong_or_missing_is_refused_in_plain_words()
    {
        var admin = await SetUpAdminAsync();

        var expired = await (await UploadAsync(admin, MakePfx(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(-1), "pw"), "pw")).Content.ReadAsStringAsync();
        Assert.Contains("expired", expired);

        var wrongPassword = await (await UploadAsync(admin, MakePfx(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30), "right"), "wrong")).Content.ReadAsStringAsync();
        Assert.Contains("could not be read", wrongPassword);

        var garbage = await (await UploadAsync(admin, [1, 2, 3, 4], "")).Content.ReadAsStringAsync();
        Assert.Contains("could not be read", garbage);

        var none = await (await UploadAsync(admin, null, "")).Content.ReadAsStringAsync();
        Assert.Contains("Choose a certificate file first", none);

        Assert.False(File.Exists(Path.Combine(_dir, "data", "certs", "https.pfx"))); // nothing refused was kept
    }

    [Fact]
    public async Task Only_admins_can_manage_the_certificate()
    {
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);
        Assert.Contains("/AccessDenied", Location(await member.GetAsync(SecurePage)));
        Assert.Contains("/Login", Location(await Browser().GetAsync(SecurePage)));
    }
}
