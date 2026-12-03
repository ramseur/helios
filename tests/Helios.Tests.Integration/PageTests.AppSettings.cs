// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Apps;
using Helios.Host.Library;

namespace Helios.Tests.Integration;

/// <summary>The Settings panel on Now playing (plan W14): how an app starts and its frame limit, chosen without opening the app.</summary>
public sealed partial class PageTests
{
    private async Task<int> AddSmallBundleAppAsync(HttpClient admin, string apps, string name)
    {
        var folder = WriteBigBundle(Path.Combine(apps, name + " Bundle"));
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<!doctype html><html><head><title>x</title></head><body>hello</body></html>");
        BundlePacker.Pack(folder, new PackRequest(name + " Bundle", "1", "Tester", "MIT", "https://example.org/terms", "https://example.org/src",
            "app/index.html", [new PackBuild("wasm32", "app/module.wasm")], [], "app/NOTICES.txt"));
        return await AddBundleAppAsync(admin, name, folder);
    }

    [Fact]
    public async Task Now_playing_gives_the_picked_app_a_Settings_button_and_a_panel_for_how_it_starts_and_the_frame_limit_that_starts_nothing()
    {
        var apps = LibraryHost();   // before the host is built
        var admin = await SetUpAdminAsync();
        var id = await AddSmallBundleAppAsync(admin, apps, "Big");
        await EndOpenSessionAsync(admin);   // adding it states and opens it; this test is about an app that is not running

        var page = await GetAsync(admin, $"/?appId={id}");
        Assert.Contains($"href=\"#settings-{id}\"", page);                       // the button on the app's card
        Assert.Contains($"id=\"settings-{id}\"", page);
        Assert.Contains("class=\"section settings-panel\"", page);              // hidden until the button is pressed (CSS :target), so the page stays simple
        Assert.Contains("Settings for Big", page);
        Assert.Contains("Only for you, kept in this browser", page);
        Assert.Contains("Big is not running. What you choose here is used the next time you open it, and none of this starts it.", page);
        Assert.Contains("How it starts", page);
        foreach (var mode in new[] { "normal", "wide", "full" }) Assert.Contains($"name=\"start-{id}\" value=\"{mode}\"", page);
        Assert.Contains("Press to go full screen", page);                       // full screen needs a click, so the Launch page shows this button
        Assert.Contains("Frame limit", page);
        Assert.Contains("Match my screen", page);
        Assert.Contains("Use this for every app", page);
        Assert.Contains("Use my default again", page);
        Assert.Contains("/js/prefs.", page);   // linked by its fingerprinted name (prefs.<fingerprint>.js)
        Assert.Contains("/js/app-settings.", page);
        Assert.DoesNotContain(">End<", page);                       // looking at settings opened nothing
    }

    [Fact]
    public async Task For_the_open_app_the_panel_says_the_choices_are_used_when_the_person_goes_back_to_it()
    {
        var apps = LibraryHost();   // before the host is built
        var admin = await SetUpAdminAsync();
        var id = await AddSmallBundleAppAsync(admin, apps, "Big");
        await OpenAppAsync(admin, id);

        var page = await GetAsync(admin, "/");
        Assert.Contains($"href=\"#settings-{id}\"", page);
        Assert.Contains("Big is open. What you choose here is used when you go back to it.", page);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "class=\"section settings-panel\""));   // one app, one panel
    }

    [Fact]
    public async Task The_start_mode_and_frame_limit_live_in_one_script_the_Launch_page_and_the_panel_both_use()
    {
        var admin = await SetUpAdminAsync();
        var prefs = await admin.GetStringAsync("/js/prefs.js");
        Assert.Contains("helios.start.app.", prefs);
        Assert.Contains("helios.fpsLimit.app.", prefs);
        Assert.Contains("helios.launch.wide", prefs);                           // the old one value for every app is still read as the default, so nobody's choice changes
        Assert.DoesNotContain("fetch(", prefs);                                  // nothing is sent anywhere
        Assert.DoesNotContain("XMLHttpRequest", prefs);

        var panel = await admin.GetStringAsync("/js/app-settings.js");
        Assert.DoesNotContain("localStorage", panel);                            // the panel never keeps its own copy: it goes through prefs.js
        Assert.Contains("P.setStart(id, r.value)", panel);
        Assert.Contains("P.forgetLimit(id)", panel);

        var launch = await admin.GetStringAsync("/js/launch.js");
        Assert.DoesNotContain("localStorage", launch);                           // the Launch page goes through prefs.js too
    }
}
