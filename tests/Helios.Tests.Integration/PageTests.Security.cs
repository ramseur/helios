// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.RegularExpressions;
using Helios.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Helios.Tests.Integration;

/// <summary>Browser security headers, no inline script, and limits on how much one client can ask for.</summary>
public sealed partial class PageTests
{
    [GeneratedRegex(@"<[^>]*\son[a-z]+\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex InlineHandlerPattern();

    [GeneratedRegex(@"<script(?![^>]*\ssrc=)", RegexOptions.IgnoreCase)]
    private static partial Regex InlineScriptPattern();

    [Fact]
    public async Task Every_page_carries_headers_that_stop_framing_sniffing_and_foreign_scripts()
    {
        var admin = await SetUpAdminAsync();

        foreach (var url in new[] { "/", "/Admin", "/Legal", "/api/health" })
        {
            var response = await admin.GetAsync(url);
            var csp = string.Join(' ', response.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("script-src 'self';", csp);        // no inline script, no other site's script
            Assert.Contains("default-src 'none'", csp);
            Assert.Contains("frame-ancestors 'none'", csp);
            Assert.Contains("form-action 'self'", csp);
            Assert.Contains("object-src 'none'", csp);
            Assert.DoesNotContain("script-src 'self' 'unsafe", csp);
            Assert.Contains("style-src 'self';", csp);         // no inline style either
            Assert.DoesNotContain("'unsafe-inline'", csp);
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        }

        var script = await admin.GetAsync("/js/site.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Equal("nosniff", script.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.DoesNotContain("no-store", script.Headers.CacheControl?.ToString() ?? "");
    }

    [Fact]
    public async Task A_hostile_host_header_cannot_change_the_policy()
    {
        Assert.Contains("connect-src 'self';", SecurityHeaders.ContentSecurityPolicy);
        Assert.DoesNotContain("ws:", SecurityHeaders.ContentSecurityPolicy);

        var browser = Browser();
        var request = new HttpRequestMessage(HttpMethod.Get, "/Login");
        request.Headers.Host = "evil.com";
        var csp = string.Join(' ', (await browser.SendAsync(request)).Headers.GetValues("Content-Security-Policy"));
        Assert.DoesNotContain("script-src *", csp);
        Assert.Equal(SecurityHeaders.ContentSecurityPolicy, csp);
    }

    [Theory]
    [InlineData("/Account/Settings", "/Account/Settings")]                  // a page on this site: kept
    [InlineData("//evil.example/x", "/")]                                   // protocol-relative: another site
    [InlineData("/\\evil.example", "/")]                                  // some browsers read /\ as //
    [InlineData("\\\\evil.example", "/")]
    [InlineData("https://evil.example/x", "/")]
    [InlineData("http://localhost.evil.example/", "/")]
    [InlineData("javascript:alert(1)", "/")]
    [InlineData("", "/")]
    public async Task Signing_in_only_ever_returns_to_a_page_on_this_site(string returnUrl, string expected)
    {
        Host();
        await SetUpAdminAsync();
        var browser = Browser();

        var response = await LoginAsync(browser, "admin", AdminPassword, returnUrl);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expected, Location(response));   // never another site, whatever the address asked for
    }

    [Fact]
    public async Task No_page_uses_an_inline_script_or_an_inline_event_handler()
    {
        var admin = await SetUpAdminAsync();

        var checkedPages = 0;
        foreach (var url in new[]
        {
            "/", "/Legal", "/Account/Settings", "/Admin", "/Admin/Users", "/Admin/Audit", "/Admin/Library",
            "/Admin/Library/Categories", "/Admin/Library/Providers", "/Admin/Library/Add", "/Admin/Library/ChooseFolder",
        })
        {
            var response = await admin.GetAsync(url);
            if (response.StatusCode != HttpStatusCode.OK) continue;
            var html = await response.Content.ReadAsStringAsync();
            Assert.False(InlineHandlerPattern().IsMatch(html), $"{url} has an inline event handler, which the Content-Security-Policy blocks");
            Assert.False(InlineScriptPattern().IsMatch(html), $"{url} has an inline script, which the Content-Security-Policy blocks");
            Assert.DoesNotMatch(new Regex(@"<[^>]+\sstyle\s*=", RegexOptions.IgnoreCase), html.Replace("<li style=\"display:none\"></li>", ""));   // also what ASP.NET writes itself; its empty validation-summary item is hidden by site.css instead
            checkedPages++;
        }

        foreach (var url in new[] { "/Login" })
            Assert.DoesNotMatch(new Regex(@"<[^>]+\sstyle\s*=", RegexOptions.IgnoreCase), (await Browser().GetStringAsync(url)).Replace("<li style=\"display:none\"></li>", ""));
        Assert.True(checkedPages >= 8);
    }

    [Fact]
    public void No_page_source_has_an_inline_style_attribute_or_a_style_block()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Helios.Host", "Pages"))) dir = dir.Parent;
        Assert.NotNull(dir);

        var pattern = new Regex(@"<style[\s>]|\sstyle\s*=", RegexOptions.IgnoreCase);
        var offenders = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "Helios.Host", "Pages"), "*.cshtml", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(dir.FullName, "src", "Helios.Host", "wwwroot", "js"), "*.js"))
            .Where(f => pattern.IsMatch(File.ReadAllText(f)) || File.ReadAllText(f).Contains("setAttribute('style'") || File.ReadAllText(f).Contains("cssText"))
            .Select(f => Path.GetRelativePath(dir.FullName, f)).ToList();
        Assert.True(offenders.Count == 0, "The Content-Security-Policy blocks inline styles. Use a class in site.css instead: " + string.Join(", ", offenders));
    }

    [Fact]
    public async Task Confirming_and_copying_are_data_attributes_handled_by_a_script_file()
    {
        var admin = await SetUpAdminAsync();
        var site = await admin.GetStringAsync("/js/site.js");
        Assert.Contains("dataset.confirm", site);
        Assert.Contains("button[data-copy]", site);
        Assert.Contains("/js/site.", await GetAsync(admin, "/"));
    }

    [Fact]
    public async Task One_address_cannot_flood_the_host_with_requests()
    {
        var limited = Host().WithWebHostBuilder(b => b.UseSetting("Helios:RequestsPerMinute", "5"));
        _disposables.Add(limited);
        var client = limited.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        _disposables.Add(client);

        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 10; i++) codes.Add((await client.GetAsync("/api/health")).StatusCode);

        Assert.Equal(5, codes.Count(c => c == HttpStatusCode.OK));
        Assert.Equal(5, codes.Count(c => c == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public void Request_bodies_are_capped()
    {
        var limits = Host().Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits;
        Assert.Equal(1024 * 1024, limits.MaxRequestBodySize);
    }
}
