// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text;
using Helios.Apps;
using Helios.Host.Library;

namespace Helios.Tests.Integration;

/// <summary>The frames a person sees are counted by a small script Helios puts at the top of an app's entry page, so the bar can show them for any app.</summary>
public sealed partial class PageTests
{
    private static byte[] Utf8(string text) => new UTF8Encoding(false).GetBytes(text);

    [Fact]
    public void The_frame_script_goes_right_after_the_head_tag_and_the_rest_of_the_page_is_unchanged()
    {
        var page = "<!doctype html>\n<html lang=\"en\">\n<head lang=\"en\"><title>Game</title></head><body>hi</body></html>";
        var result = Encoding.UTF8.GetString(FrameProbe.Inject(Utf8(page))!);

        Assert.Equal(page.Replace("<head lang=\"en\">", "<head lang=\"en\">" + FrameProbe.Script), result);
        Assert.Contains("type:'frames'", result);
    }

    [Fact]
    public void The_script_also_reports_storage_and_answers_a_keep_request_only_from_the_portal_frame()
    {
        var script = FrameProbe.Script;
        Assert.Contains("type:'storage'", script);
        Assert.Contains("navigator.storage", script);
        Assert.Contains("type!=='persist'", script);
        Assert.Contains("e.source!==parent", script);                       // a request from any other window is ignored
        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("eval(", script);
        Assert.Equal(1, script.Split("__heliosFrames=1").Length - 1);       // the guard that stops it running twice
    }

    [Fact]
    public void The_script_reports_the_memory_the_app_uses_where_the_browser_can_measure_it()
    {
        var script = FrameProbe.Script;
        Assert.Contains("w.crossOriginIsolated&&typeof performance.measureUserAgentSpecificMemory==='function'", script); // only where the browser offers it
        Assert.Contains("type:'memory',bytes:r.bytes||0", script);           // one plain number
        Assert.Contains("setTimeout(mem,15000)", script);                     // one measurement at a time, never overlapping
    }

    [Fact]
    public void The_script_holds_the_app_to_a_frame_limit_only_when_the_portal_frame_asks_and_only_for_0_or_30_to_120()
    {
        var script = FrameProbe.Script;
        Assert.Contains("type!=='fps-limit'", script);
        Assert.Contains("e.source!==parent", script);                       // only the portal frame can set it
        Assert.Contains("v===0||(v>=30&&v<=120&&v===Math.floor(v))", script); // nothing else is accepted
        Assert.Contains("w.cancelAnimationFrame", script);                    // cancelling a frame request still works under the wrapper
        Assert.Contains("type:'probe'", script);                              // tells the portal it is in place, so the saved limit is sent at once
        Assert.Contains("limit:lim", script);
    }

    [Theory]
    [InlineData("<html><body>no head</body></html>", "<html>")]
    [InlineData("<HTML LANG=en><BODY></BODY></HTML>", "<HTML LANG=en>")]
    public void Without_a_head_tag_the_script_goes_after_the_html_tag(string page, string after)
    {
        var result = Encoding.UTF8.GetString(FrameProbe.Inject(Utf8(page))!);
        Assert.StartsWith(after + FrameProbe.Script, result);
    }

    [Fact]
    public void A_page_that_cannot_be_changed_safely_is_left_exactly_as_it_is()
    {
        Assert.Null(FrameProbe.Inject(Utf8("<title>no head or html tag</title>")));
        Assert.Null(FrameProbe.Inject([]));
        Assert.Null(FrameProbe.Inject([0x3C, 0x68, 0x65, 0x61, 0x64, 0x3E, 0xFF, 0xFE, 0xFA]));               // not valid UTF-8: <head> then bytes that are not text
        Assert.Null(FrameProbe.Inject(Utf8("<head>" + new string('x', FrameProbe.MaxPageBytes) + "</head>")));  // very large
        var once = FrameProbe.Inject(Utf8("<head></head>"))!;
        Assert.Null(FrameProbe.Inject(once));                                                                  // never added twice
    }

    [Fact]
    public void A_byte_order_mark_at_the_start_of_the_page_is_kept()
    {
        var page = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Utf8("<head></head>")).ToArray();
        var result = FrameProbe.Inject(page)!;

        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, result[..3]);
        Assert.Equal(1, Encoding.UTF8.GetString(result).Split("<script>").Length - 1);
    }

    [Fact]
    public async Task The_entry_page_is_served_with_the_frame_script_and_every_other_file_exactly_as_it_is()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<!doctype html><html><head><title>Pixel</title></head><body>hello</body></html>");
        var fingerprint = BundlePacker.Pack(folder, new PackRequest("Pixel Bundle", "v1", "Tester", "MIT", "https://example.org/terms", "https://example.org/src",
            "app/index.html", [new PackBuild("wasm32", "app/module.wasm")], [], "app/NOTICES.txt")).Fingerprint!;
        Assert.NotNull(fingerprint);
        var id = await AddBundleAppAsync(admin, "Pixel", folder);
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var root = frame[..frame.IndexOf("index.html", StringComparison.Ordinal)];

        var page = await admin.GetAsync(frame);
        var body = await page.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        Assert.Contains("<head>" + FrameProbe.Script + FrameProbe.KeepScript.Replace("@KEY@", $"{id}-{fingerprint}") + FrameProbe.NoBootListScript + "<title>Pixel</title>", body);   // an app with its own build also gets the script that keeps its module on the device, and (this one has no boot.json) the flag that says so
        Assert.Equal(Encoding.UTF8.GetByteCount(body), page.Content.Headers.ContentLength);

        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(folder, "app", "module.wasm")), await admin.GetByteArrayAsync(root + "module.wasm"));
        Assert.Equal("Test bundle: MIT", await admin.GetStringAsync(root + "NOTICES.txt"));

        // The approved files on disk were not touched: the build is still the approved one.
        Assert.Equal(GateOutcome.Ok, BundleGate.Check(folder, fingerprint).Outcome);
        Assert.DoesNotContain("__heliosFrames", await File.ReadAllTextAsync(Path.Combine(folder, "app", "index.html")));
    }

    [Fact]
    public async Task An_entry_page_with_no_head_or_html_tag_is_served_untouched()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));   // its page is just <title>v1</title>
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));

        Assert.Equal("<title>v1</title>", await admin.GetStringAsync(frame));
    }

    [Fact]
    public async Task The_launch_page_shows_frames_from_the_app_itself_or_the_frame_script_or_the_page()
    {
        var admin = await SetUpAdminAsync();
        var js = await admin.GetStringAsync("/js/launch.js");

        Assert.Contains("data.type === 'frames'", js);                      // the count from the script in the app's page
        Assert.Contains("function framesText()", js);
        Assert.Contains("'screen ' + Math.round(browserFps)", js);        // last resort, labelled so it is not taken for the app's own rate
        Assert.Contains("Frames the app is drawing", js);
    }
}
