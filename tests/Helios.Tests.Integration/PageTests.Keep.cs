// SPDX-License-Identifier: BUSL-1.1
using System.Text;
using Helios.Apps;
using Helios.Host.Library;

namespace Helios.Tests.Integration;

/// <summary>The script that keeps an app's WebAssembly download on the device (plan: big apps, step 2b).</summary>
public sealed partial class PageTests
{
    private static readonly string KeepKey = "7-" + new string('a', 64);

    [Fact]
    public void The_keep_script_is_added_only_with_a_well_formed_key_and_after_the_frame_script()
    {
        var page = Encoding.UTF8.GetBytes("<html><head><title>x</title></head></html>");

        var kept = Encoding.UTF8.GetString(FrameProbe.Inject(page, KeepKey)!);
        Assert.StartsWith("<html><head>" + FrameProbe.Script + "<script>", kept);
        Assert.Contains("K='" + KeepKey + "'", kept);
        Assert.DoesNotContain("@KEY@", kept);
        Assert.Equal(1, kept.Split("__heliosKeep=1").Length - 1);

        // Anything that is not "app number, a dash, a 64-letter build fingerprint" is ignored: the page gets only the frame script. The key is written into a script, so this matters.
        foreach (var bad in new[] { "", "x", "7-abc", "7-" + new string('A', 64), "7-" + new string('a', 63) + "'", "7-" + new string('a', 64) + "';alert(1);'", "-" + new string('a', 64), "1234567890-" + new string('a', 64) })
        {
            var plain = Encoding.UTF8.GetString(FrameProbe.Inject(page, bad)!);
            Assert.DoesNotContain("__heliosKeep", plain);
        }
        Assert.DoesNotContain("__heliosKeep", Encoding.UTF8.GetString(FrameProbe.Inject(page)!));   // no key (an app with no build of its own): nothing is kept
    }

    [Fact]
    public void The_keep_script_leaves_everything_but_a_plain_wasm_download_alone()
    {
        // The rules are in the script text: whole, same-origin, GET, .wasm, no range, no abort signal; a size floor; the store named by app and build, and older builds' stores removed.
        var script = FrameProbe.KeepScript;
        Assert.Contains("method!=='GET'", script);
        Assert.Contains("url.origin!==location.origin", script);
        Assert.Contains(".wasm", script);
        Assert.Contains("h.has('range')", script);
        Assert.Contains("init.signal", script);
        Assert.Contains("r.status===200", script);
        Assert.Contains("MIN=524288", script);
        Assert.Contains("cs.delete(k)", script);
        Assert.Contains("'helios-wasm-'+K", script);
        Assert.Contains("return plain();", script);                       // any doubt: the request goes out as usual
        Assert.DoesNotContain("<script src", script);                      // nothing loaded from anywhere
        Assert.DoesNotContain("\\", script);                               // no escapes to get wrong when it is written into a page
    }

    [Fact]
    public async Task An_app_with_its_own_build_gets_the_keep_script_on_its_entry_page_and_other_files_do_not()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<!doctype html><html><head><title>Pixel</title></head><body>hello</body></html>");
        var fingerprint = BundlePacker.Pack(folder, new PackRequest("Pixel Bundle", "v1", "Tester", "MIT", "https://example.org/terms", "https://example.org/src",
            "app/index.html", [new PackBuild("wasm32", "app/module.wasm")], [], "app/NOTICES.txt")).Fingerprint!;
        var id = await AddBundleAppAsync(admin, "Pixel", folder);

        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var page = await admin.GetStringAsync(frame);
        Assert.Contains($"K='{id}-{fingerprint}'", page);                  // this app, this approved build
        Assert.Contains("__heliosFrames", page);

        var baseUrl = frame[..frame.IndexOf("/app/", StringComparison.Ordinal)];
        Assert.DoesNotContain("__heliosKeep", await admin.GetStringAsync($"{baseUrl}/app/NOTICES.txt"));   // other files are sent exactly as they are
    }
}
