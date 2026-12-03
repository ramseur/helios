// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.RegularExpressions;

namespace Helios.Tests.Integration;

/// <summary>The Help page (doc/design/help.html): one page for everyone, with the admin guide only for admins.</summary>
public sealed partial class PageTests
{
    [GeneratedRegex(@"<[^>]+\sstyle\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex InlineStyleAttribute();

    [Fact]
    public async Task Help_is_in_the_side_menu_for_everyone_and_covers_every_built_feature()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        foreach (var who in new[] { admin, member })
        {
            var page = WebUtility.HtmlDecode(await GetAsync(who, "/Help"));
            Assert.Matches(@"<a[^>]*aria-current=""page""[^>]*>[^<]*<svg[^>]*>.*?</svg>Help</a>", page);   // the menu marks it as the current page
            foreach (var part in new[]
            {
                "Getting started", "The Library, and your statement", "Playing an app", "Open and recent apps", "The bar under the app, and Details",
                "Frame rate and the frame limit", "Memory and saved games", "Is my device ready?", "Browsers and devices",
                "When something goes wrong", "Your privacy", "Not there yet",
                "Confirm and open", "Needs your statement", "Wide", "Fullscreen", "Copy details for an admin", "Match my screen",
                "Ask the browser to keep it", "Open it anyway", "href=\"/Check\"", "Check this device now",
            })
                Assert.Contains(part, page);
            Assert.DoesNotMatch(InlineStyleAttribute(), page);                           // the Content-Security-Policy allows no inline styles
        }

        // The menu link is on a page that has nothing to do with Help.
        Assert.Contains("href=\"/Help\"", await GetAsync(member, "/"));
    }

    [Fact]
    public async Task The_admin_guide_is_shown_only_to_admins()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        var forAdmin = WebUtility.HtmlDecode(await GetAsync(admin, "/Help"));
        Assert.Contains("If you look after Helios", forAdmin);
        Assert.Contains("id=\"admins\"", forAdmin);
        Assert.Contains("--recover", forAdmin);
        foreach (var link in new[] { "/Admin", "/Admin/Users", "/Admin/Library", "/Admin/Library/Build", "/Admin/Secure", "/Admin/Audit" })
            Assert.Contains($"href=\"{link}\"", forAdmin);

        var forMember = WebUtility.HtmlDecode(await GetAsync(member, "/Help"));
        Assert.DoesNotContain("If you look after Helios", forMember);
        Assert.DoesNotContain("id=\"admins\"", forMember);
        Assert.DoesNotContain("--recover", forMember);
        Assert.DoesNotContain("href=\"/Admin", forMember);
    }

    [Fact]
    public async Task Help_needs_a_sign_in()
    {
        Host();
        await SetUpAdminAsync();
        var response = await Browser().GetAsync("/Help");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Login", Location(response));
    }

    private static readonly string[] DesignAhead = [];

    [Fact]
    public async Task Every_section_in_the_Help_design_is_on_the_page()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var page = Words(WebUtility.HtmlDecode(await GetAsync(admin, "/Help")));
        var mock = Words(DesignPage("help.html"));
        foreach (var heading in Regex.Matches(DesignPage("help.html"), @"<h2[^>]*>(?:\d+\.\s*)?([^<]+)</h2>").Select(m => m.Groups[1].Value).Where(h => h != "On this page"))
        {
            Assert.Contains(heading, mock);
            if (DesignAhead.Contains(heading)) continue;   // drawn in the design, built later
            Assert.Contains(heading, page);
        }
    }
}
