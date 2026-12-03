// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using static Helios.Tests.Integration.InstallTestSupport;

namespace Helios.Tests.Integration;

/// <summary>Browser support: Launch carries what each build of the app needs, so the page can compare it with the browser before the app starts.</summary>
public sealed partial class PageTests
{
    [Fact]
    public async Task Launch_hands_the_page_what_each_build_needs_and_loads_the_feature_check_before_the_launch_script()
    {
        ShipSample();
        Host();
        var admin = await SetUpAdminAsync();
        var id = await AddSampleAsync(admin);
        await StateAsync(admin, id);
        var session = await OpenAppAsync(admin, id);

        var launch = WebUtility.HtmlDecode(await GetAsync(admin, $"/Launch?session={session}"));
        Assert.Contains("data-builds=\"[{\"target\":\"wasm32\",\"requires\":[", launch);
        Assert.True(launch.IndexOf("/js/features.", StringComparison.Ordinal) < launch.IndexOf("/js/launch.", StringComparison.Ordinal));
        Assert.Contains("id=\"btn-open-anyway\" hidden", launch);   // shown only when no build can run in this browser

        var script = await GetAsync(admin, "/js/features.js");
        foreach (var part in new[] { "HeliosFeatures", "detect", "check", "memory64", "threads", "simd" }) Assert.Contains(part, script);
        Assert.DoesNotContain("userAgent", script);                  // features are measured, never guessed from the browser's name
    }

    [Fact]
    public async Task The_readme_and_the_help_tab_say_which_browsers_have_been_tried_and_call_the_rest_not_tested()
    {
        ShipSample();
        Host();
        var admin = await SetUpAdminAsync();
        var id = await AddSampleAsync(admin);
        await StateAsync(admin, id);
        var launch = WebUtility.HtmlDecode(await GetAsync(admin, $"/Launch?session={await OpenAppAsync(admin, id)}"));
        Assert.Contains("Browsers.", launch);
        Assert.Contains("are not tested yet", launch);
    }
}
