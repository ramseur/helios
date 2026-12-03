// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Apps;

namespace Helios.Tests.Integration;

/// <summary>The Helios Check test app ships with Helios: the Apps page offers it, one click adds it with its fingerprint approved, and it is never added by itself.</summary>
public sealed partial class PageTests
{
    private const string AppsPage = "/Admin/Library";
    private const string CatalogPage = "/Admin/Library/Catalog";
    private string? _samplesRoot;
    private string? _catalogPath;

    /// <summary>
    /// Set before <c>Host()</c> by a test about the portal's own static files as a published host sends them: compressed once at build time, with the build's own ETags. A Development host
    /// reloads static files at runtime and compresses them itself, with no compression, so it would say nothing about the build.
    /// </summary>
    private bool _staticAssetsAsBuilt;

    /// <summary>A shipped-looking sample: a small bundle in samples/helios-check beside a throwaway Helios, found through Helios:SamplesPath.</summary>
    private string ShipSample(bool valid = true)
    {
        _samplesRoot = Path.Combine(_dir, "shipped-samples");
        var folder = Path.Combine(_samplesRoot, "helios-check");
        Directory.CreateDirectory(Path.Combine(folder, "app"));
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<html>Helios Check</html>");
        File.WriteAllBytes(Path.Combine(folder, "app", "index.wasm"), valid ? [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0] : "nope"u8.ToArray());
        BundlePacker.Pack(folder, new PackRequest("Helios Check", "1.0.0", "Helios", "CC0-1.0",
            "https://creativecommons.org/publicdomain/zero/1.0/legalcode", "https://example.org/src", "app/index.html", [new PackBuild("wasm32", "app/index.wasm")], [], null));
        return folder;
    }

    /// <summary>Adds the Helios Check test app from the Catalog tab, the way an admin would, and returns its id.</summary>
    private async Task<int> AddSampleAsync(HttpClient admin)
    {
        await SubmitAsync(admin, CatalogPage, CatalogPage + "?handler=AddSample");
        return (await ItemsAsync()).Single(i => i.Name == "Helios Check").Id;
    }

    [Fact]
    public async Task The_catalog_offers_the_shipped_Helios_Check_app_and_one_click_adds_it_with_its_fingerprint_approved()
    {
        var folder = ShipSample();
        Host();
        var admin = await SetUpAdminAsync();

        var page = WebUtility.HtmlDecode(await GetAsync(admin, CatalogPage));
        Assert.Contains("Helios Check", page);
        Assert.Contains("Available", page);
        Assert.Contains("CC0-1.0", page);
        Assert.DoesNotContain("Try Helios with a test app", WebUtility.HtmlDecode(await GetAsync(admin, AppsPage)));   // the Apps tab no longer offers it
        Assert.Contains(BundleGate.Check(folder, null).Fingerprint![..12], page); // what adding it approves is shown first

        var added = await SubmitAsync(admin, CatalogPage, CatalogPage + "?handler=AddSample");
        Assert.Equal(HttpStatusCode.Redirect, added.StatusCode);

        var catalogAfter = WebUtility.HtmlDecode(await GetAsync(admin, CatalogPage));
        Assert.Contains("Added", catalogAfter);                       // the entry stays, now marked Added
        Assert.DoesNotContain("AddSample", catalogAfter);             // and has no Add button
        var after = WebUtility.HtmlDecode(await GetAsync(admin, AppsPage));
        Assert.Contains("Helios Check", after);
        Assert.Contains("App folder (its own build)", after);
        Assert.Contains("Approved", after);
        Assert.Contains(await AuditEntriesAsync(), e => e.Action == "Added the Helios Check test app");
        Assert.Contains("Helios Check", await GetAsync(admin, "/"));  // it is in the Library people open from
    }

    [Fact]
    public async Task Nothing_is_offered_when_the_shipped_copy_is_missing_and_adding_it_is_refused()
    {
        _samplesRoot = Path.Combine(_dir, "no-samples"); // a Helios whose sample folder is not there
        Host();
        var admin = await SetUpAdminAsync();

        Assert.DoesNotContain("Helios Check", await GetAsync(admin, CatalogPage));

        var refused = await SubmitAsync(admin, CatalogPage, CatalogPage + "?handler=AddSample");
        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Contains("isn't available on this host", WebUtility.HtmlDecode(await GetAsync(admin, CatalogPage)));
        Assert.DoesNotContain(await AuditEntriesAsync(), e => e.Action == "Added the Helios Check test app");
    }

    [Fact]
    public async Task A_shipped_copy_that_does_not_validate_is_not_offered()
    {
        ShipSample(valid: false);
        Host();
        var admin = await SetUpAdminAsync();

        Assert.DoesNotContain("Helios Check", await GetAsync(admin, CatalogPage));
    }

    [Fact]
    public async Task Members_cannot_add_the_sample_app()
    {
        ShipSample();
        Host();
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);

        Assert.NotEqual(HttpStatusCode.OK, (await member.PostAsync(CatalogPage + "?handler=AddSample", new StringContent(""))).StatusCode);
        Assert.DoesNotContain(await AuditEntriesAsync(), e => e.Action == "Added the Helios Check test app");
    }

    [Fact]
    public async Task The_real_shipped_Helios_Check_bundle_is_valid_and_opens_and_is_served_from_the_app_address_with_the_right_headers()
    {
        Host();                                          // no test sample: the copy that ships with Helios (samples/helios-check) is used
        var admin = await SetUpAdminAsync();
        Assert.Contains("Helios Check", await GetAsync(admin, CatalogPage));

        var id = await AddSampleAsync(admin);
        await StateAsync(admin, id);
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        Assert.StartsWith("http://127.0.0.1/t/", frame);
        var baseUrl = frame[..frame.IndexOf("/app/", StringComparison.Ordinal)];

        var page = await admin.GetAsync(frame);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Helios Check", await page.Content.ReadAsStringAsync());
        var csp = string.Join(' ', page.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("'wasm-unsafe-eval'", csp);
        Assert.Contains("connect-src 'self';", csp);                     // the app contacts no other website
        Assert.Equal("require-corp", page.Headers.GetValues("Cross-Origin-Embedder-Policy").Single());
        Assert.Equal("same-origin", page.Headers.GetValues("Cross-Origin-Opener-Policy").Single());

        var wasm = await admin.GetAsync($"{baseUrl}/app/index.wasm");
        Assert.Equal("application/wasm", wasm.Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"{baseUrl}/app/index.js")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{baseUrl}/build.json")).StatusCode);
    }

    [Fact]
    public async Task The_launch_page_gives_the_app_the_window_with_a_slim_status_bar_and_a_details_panel_that_shows_the_apps_license_source_and_notices()
    {
        Host();                                          // the real shipped Helios Check
        var admin = await SetUpAdminAsync();
        var id = await AddSampleAsync(admin);
        await StateAsync(admin, id);
        var session = await OpenAppAsync(admin, id);

        var response = await admin.GetAsync($"/Launch?session={session}");
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        // the app, the bar under it, and the controls
        Assert.Contains("id=\"app-frame\"", html);
        Assert.Contains("sandbox=\"allow-scripts allow-same-origin allow-pointer-lock\"", html);
        Assert.Contains("id=\"btn-fullscreen\"", html);
        Assert.Contains("id=\"btn-wide\"", html);
        Assert.Contains("id=\"dock-toggle\"", html);
        Assert.Contains("aria-expanded=\"false\"", html);   // Details starts closed: the app gets the room
        Assert.Matches("<div class=\"dock-panel\" id=\"dock-panel\" hidden>", html);
        Assert.Contains("Starting Helios Check...", html);   // the cover shown until the app is up
        Assert.Matches(@"data-app-origin=""http://127\.0\.0\.1""", html); // so the page can check who sends it messages
        Assert.Contains("data-insecure=\"false\"", html);
        Assert.Matches("data-app-shared=\"(true|false)\"", html);   // tells the page whether erasing this app's storage also erases other apps' (apps share one address when the ports are off)

        // the App tab: what the build says about itself (the license notice standard)
        Assert.Contains("CC0-1.0", html);
        Assert.Contains("href=\"https://creativecommons.org/publicdomain/zero/1.0/legalcode\"", html);
        Assert.Contains("href=\"https://github.com/ramseur/helios\"", html);
        var notices = System.Text.RegularExpressions.Regex.Match(html, @"href=""(http://127\.0\.0\.1/t/[^""]+NOTICES-NOTICE\.txt)""");
        Assert.True(notices.Success, "the Notices link is missing");
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(notices.Groups[1].Value)).StatusCode);
        Assert.Matches("Build fingerprint</td><td><code>[0-9a-f]{12}</code>", html);

        // the page's own script is a file (the portal's policy allows no inline script) and no handler is written into the markup
        Assert.Contains("/js/launch.", html);
        Assert.DoesNotMatch(@"<script(?![^>]*\bsrc=)", html);
        Assert.DoesNotMatch(@"\son(click|load|error|message)=", html);
        Assert.Contains("script-src 'self'", string.Join(' ', response.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public async Task The_launch_script_only_trusts_messages_from_the_apps_own_frame_and_shows_them_as_plain_text()
    {
        Host();
        var admin = await SetUpAdminAsync();

        var script = await (await admin.GetAsync("/js/launch.js")).Content.ReadAsStringAsync();

        Assert.Contains("event.origin !== appOrigin", script);
        Assert.Contains("event.source !== frame.contentWindow", script);
        Assert.Contains("data.helios !== 1", script);
        Assert.Contains("prefs.start(appKey)", script);          // how the app starts comes from prefs.js, the same place the Settings panel on Now playing writes
        Assert.Contains("prefs.setStart(appKey, on ? 'wide' : 'normal')", script);   // and Wide or Normal on this page is saved for this app, like the frame limit
        Assert.Contains("press-full", script);                   // full screen needs a click, so a button is shown over the app
        Assert.Contains("size(state.storage.usage) + ' stored'", script);
        Assert.Contains("'nothing stored'", script);                           // always there once measured, even for an app that keeps nothing   // the bar shows what the app keeps in the browser, next to the frames
        Assert.Contains("[aheadText(), framesText(), storedText(), memoryText()]", script);   // the bar is frames and storage; what the app says about itself is in Details > App
        Assert.Contains("Summary from the app", script);
        Assert.Contains("type: 'clear-all'", script);           // Erase everything exists...
        Assert.Contains("state.eraseStep = 1", script);          // ...but only after the person is asked in the row first
        Assert.Contains("appOrigin !== window.location.origin", script);   // and never on the portal's own address
        Assert.DoesNotContain("innerHTML", script);          // everything the app sends is set as text
        Assert.DoesNotContain("eval(", script);
        Assert.DoesNotContain("document.write", script);
    }

    [Fact]
    public async Task Now_playing_shows_the_open_app_as_a_cover_card_with_Open_and_End_and_the_chosen_app_before_it_is_opened()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var id = await AddSampleAsync(admin);
        await StateAsync(admin, id);
        await EndOpenSessionAsync(admin);   // stating opens the app; this test is about the card before it is opened

        // chosen but not opened: a card with its status, Open and a way back
        var chosen = WebUtility.HtmlDecode(await GetAsync(admin, $"/?appId={id}"));
        Assert.Matches("class=\"[^\"]*\\bcover\\b", chosen);
        Assert.Contains("Approved", chosen);                 // stated; it was opened and ended by the statement page, so it says when it was last played
        Assert.DoesNotContain("Running", chosen);

        // opened: the app, running, with Open and End, and what Leave and End mean
        var session = await OpenAppAsync(admin, id);
        var open = WebUtility.HtmlDecode(await GetAsync(admin, "/"));
        Assert.Contains("Your library", open);
        Assert.Contains("One app runs at a time for now", open);
        Assert.Matches("class=\"[^\"]*\\bcover\\b", open);
        Assert.Contains("class=\"hit\"", open);           // the whole card opens the app
        Assert.DoesNotContain(">Open<", open);               // so there is no separate Open button
        Assert.Matches(@"Running</span>\s*<span class=""hint"">since \d\d:\d\d", open);
        Assert.Contains("href=\"/Launch\"", open);                  // the card goes to the plain Launch address: no session number
        Assert.DoesNotContain("/Launch?session=", open);
        Assert.Contains("handler=End", open);
        Assert.Contains("<b>Leave</b>", open);
        Assert.DoesNotContain("<div class=\"panel", System.Text.RegularExpressions.Regex.Replace(open, "<section class=\"section settings-panel\".*?</section>", "", System.Text.RegularExpressions.RegexOptions.Singleline).Replace("panel-", ""));   // cards, not plain boxes (the Settings panels are hidden until their button is pressed)
    }

    private static string DesignPage(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Helios.slnx"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "doc", "design", name));
    }

    [Fact]
    public async Task The_launch_and_now_playing_mocks_match_the_real_pages_with_the_app_winning()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var id = await AddSampleAsync(admin);
        await StateAsync(admin, id);
        var session = await OpenAppAsync(admin, id);

        var launchMock = DesignPage("launch.html");
        // each mock is one page: one sidebar, one main area, one body (an edit once left a second copy inside the first)
        foreach (var mock in new[] { launchMock, DesignPage("index.html") })
        {
            foreach (var tag in new[] { "<aside", "<main", "</main>", "</body>", "</html>" })
                Assert.Single(System.Text.RegularExpressions.Regex.Matches(mock, System.Text.RegularExpressions.Regex.Escape(tag)));
        }
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(launchMock, "class=\"launch-stage\""));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(launchMock, "class=\"launch\""));

        var launch = WebUtility.HtmlDecode(await GetAsync(admin, $"/Launch?session={session}"));
        foreach (var part in new[]
        {
            "class=\"launch\"", "class=\"launch-bar\"", "class=\"launch-title\"", "class=\"launch-stage\"", "class=\"launch-dock\"",
            "class=\"dock-bar\"", "class=\"dock-panel", "class=\"dock-tabs\"", "class=\"dock-table\"",
            ">Wide<", ">Fullscreen<", ">Leave<", ">End<", ">Status<", ">App<", ">Help<", ">Details<",
        })
        {
            Assert.Contains(part, launchMock);
            Assert.Contains(part, launch);
        }

        // the app wins in both: the screen comes first, the slim bar next, Details closed until asked for
        Assert.True(launchMock.IndexOf("class=\"launch-stage\"", StringComparison.Ordinal) < launchMock.IndexOf("class=\"launch-dock\"", StringComparison.Ordinal));
        Assert.True(launch.IndexOf("class=\"launch-stage\"", StringComparison.Ordinal) < launch.IndexOf("class=\"launch-dock\"", StringComparison.Ordinal));
        Assert.DoesNotMatch(@"<details[^>]*launch-dock[^>]*\sopen\b", launchMock);
        Assert.Contains("id=\"dock-panel\" hidden", launch);
        Assert.DoesNotContain("third-party code", launchMock);          // no extra text under the bar in either

        // the App tab comes first and is the one showing, in the real page and in the mock; then Status, then Help
        Assert.True(launch.IndexOf("id=\"tab-btn-app\"", StringComparison.Ordinal) < launch.IndexOf("id=\"tab-btn-status\"", StringComparison.Ordinal));
        Assert.True(launch.IndexOf("id=\"tab-btn-status\"", StringComparison.Ordinal) < launch.IndexOf("id=\"tab-btn-help\"", StringComparison.Ordinal));
        Assert.Contains("id=\"tab-btn-app\" aria-controls=\"tab-app\" aria-selected=\"true\"", launch);
        Assert.Contains("id=\"tab-app\" aria-labelledby=\"tab-btn-app\">", launch);                 // not hidden
        Assert.Contains("id=\"tab-status\" aria-labelledby=\"tab-btn-status\" hidden>", launch);
        Assert.Contains("id=\"fps-range\" min=\"30\" max=\"120\"", launch);   // the frame limit control, 30 to 120
        Assert.Contains("id=\"fps-any\" checked", launch);                    // "Match my screen" is the default
        Assert.Contains("id=\"fps-default\"", launch);                       // "Use this for every app" and "Use my default again": the limit is saved per app
        Assert.Matches("data-app-id=\"[0-9]+\"", launch);                      // what the per-app limit is saved under
        Assert.True(launchMock.IndexOf(">App</label>", StringComparison.Ordinal) < launchMock.IndexOf(">Status</label>", StringComparison.Ordinal));
        Assert.True(launchMock.IndexOf(">Status</label>", StringComparison.Ordinal) < launchMock.IndexOf(">Help</label>", StringComparison.Ordinal));
        Assert.Contains("id=\"m-app\" checked", launchMock);
        foreach (var part in new[] { "Reported by the app", "About this app", "Build fingerprint", "License terms" }) { Assert.Contains(part, launchMock); Assert.Contains(part, launch); }

        var playingMock = DesignPage("index.html");   // Now playing was merged into the Library (plan W20): one catalog, each card saying where its app is
        var playing = WebUtility.HtmlDecode(await GetAsync(admin, "/"));
        foreach (var part in new[] { "class=\"hit\"", ">End<", "Running", "<b>Leave</b>", "<b>End</b>", "Your library", ">Settings<", "One app runs at a time for now" })
        {
            Assert.Contains(part, playingMock);
            Assert.Contains(part, playing);
        }
        Assert.DoesNotContain("My open apps", playing);                 // the separate lists are gone
        Assert.DoesNotContain("Now playing", playing);
        Assert.Matches("class=\"[^\"]*\\bcover\\b", playingMock);
        Assert.Matches("class=\"[^\"]*\\bcover\\b", playing);
        Assert.DoesNotContain("Pause", playingMock);                    // parked with several apps at once
        Assert.DoesNotContain("This computer", playingMock);
    }
}
