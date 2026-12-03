// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.RegularExpressions;
using static Helios.Tests.Integration.InstallTestSupport;

namespace Helios.Tests.Integration;

/// <summary>The design pages for Manage Library, Security and the Audit log show everything the real pages show. They may show more: design comes first.</summary>
public sealed partial class PageTests
{
    private static string Words(string html) =>
        Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " ")), @"\s+", " ").Trim();

    /// <summary>What a mock promises that does not depend on data: column headings, notes, buttons and section titles.</summary>
    private static IEnumerable<string> StaticParts(string mock)
    {
        var main = Regex.Match(mock, "<main[^>]*>(.*?)</main>", RegexOptions.Singleline).Groups[1].Value;
        main = Regex.Replace(main, @"<(script|style)\b.*?</\1>", "", RegexOptions.Singleline);
        foreach (var (pattern, group) in new[] {
            (@"<th\b[^>]*>(.*?)</th>", 1), (@"<p class=""section-note""[^>]*>(.*?)</p>", 1),
            (@"<div class=""topbar"">.*?</div>", 0), (@"<h2 class=""state""[^>]*>(.*?)</h2>", 1), (@"<ul class=""rules""[^>]*>(.*?)</ul>", 0) })
        {
            foreach (Match m in Regex.Matches(main, pattern, RegexOptions.Singleline))
            {
                if (pattern.StartsWith("<div class=\"topbar\""))
                {
                    foreach (Match a in Regex.Matches(m.Value, @"<(a|button)\b[^>]*>(.*?)</\1>", RegexOptions.Singleline)) yield return Words(a.Groups[2].Value);
                    continue;
                }
                if (pattern.StartsWith("<ul class=\"rules\""))
                {
                    foreach (Match li in Regex.Matches(m.Value, @"<li\b[^>]*>(.*?)</li>", RegexOptions.Singleline)) yield return Words(li.Groups[1].Value);
                    continue;
                }
                yield return Words(m.Groups[group].Value);
            }
        }
    }

    [Fact]
    public async Task The_manage_library_security_and_audit_mocks_say_what_the_real_pages_say()
    {
        AddEmscriptenManifest();
        Host();
        var admin = await SetUpAdminAsync();
        await SubmitAsync(admin, "/Admin/Library/Catalog", "/Admin/Library/Catalog?handler=AddSample"); // so the apps table and the audit entries exist

        // Page, mock, and titles that are shown only for the state the mock draws (not for an empty host)
        var pairs = new (string Url, string Mock, string[] Skip)[]
        {
            ("/Admin/Library", "manage-apps.html", ["Add an app"]),
            ("/Admin/Library/Providers", "manage-providers.html", []),
            ("/Admin/Library/Providers/Configure?id=wasm", "provider-settings.html", []),
            ("/Admin/Library/Categories", "manage-categories.html", []),
            ("/Admin/Library/Add", "add-apps.html", ["Approve and add"]),
            ("/Admin/Library/Catalog", "catalog.html", []),
            ("/Admin/Library/Build", "build-app.html", []),
            ("/Admin/Audit", "audit-log.html", ["State: with entries", "State: nothing matches"]),
            ("/Admin", "admin-overview.html", []),
        };
        foreach (var (url, mockName, skip) in pairs)
        {
            // Design comes first, so a mock may show more than the app does. What the app shows must be in the mock.
            var realHtml = await GetAsync(admin, url);
            var mock = Words(DesignPage(mockName));
            var missing = StaticParts(realHtml).Where(p => p.Length > 0 && !skip.Contains(p) && !mock.Contains(p, StringComparison.Ordinal)).ToList();
            Assert.True(missing.Count == 0, $"{url} shows things {mockName} does not:\n- " + string.Join("\n- ", missing));
        }

        // Security: the mock draws the page with a certificate installed, the real page here has none, so compare what does not depend on that
        foreach (var (url, mockName) in new[] { ("/Admin/Secure", "admin-secure.html"), ("/Admin/AppPorts", "admin-app-ports.html") })
        {
            var real = Words(await GetAsync(admin, url));
            var mock = Words(DesignPage(mockName));
            foreach (var part in new[] { "HTTPS (SSL)", "App ports", "Why this matters", "Redirect, HSTS and reverse proxy", "Reverse proxies to trust", "use Helios away from home" })
                if (real.Contains(part, StringComparison.Ordinal) && !mock.Contains(part, StringComparison.Ordinal))
                    Assert.Fail($"{url} shows \"{part}\" and {mockName} does not.");
            Assert.DoesNotContain(" play ", real + " ");
        }

        // The real Emscripten pages have mocks too
        var framework = Words(await GetAsync(admin, "/Admin/Library/Providers/Framework?id=emscripten"));
        foreach (var part in new[] { "Back to Providers", "Helios downloads every file itself and checks each against a checksum shipped with Helios" })
        {
            Assert.Contains(part, framework);
            Assert.Contains(part, Words(DesignPage("provider-framework.html")));
        }
    }
}
