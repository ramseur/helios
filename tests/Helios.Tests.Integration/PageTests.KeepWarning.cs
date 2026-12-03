// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;
using Helios.Host.Library;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>What an app can leave on a device: said before it is opened, and shown per app on Manage Library (plan: big apps, keeping it in check).</summary>
public sealed partial class PageTests
{
    private static ParsedBuild Build(params BundleFileEntry[] files) =>
        new(new BundleManifest(1, "x", "1", null, new BundleLicense("MIT", null, null), "wasm", "app/index.html", [], [], files), files.ToDictionary(f => f.Path, f => f.Size));

    private static BundleFileEntry File_(string path, long size, bool chunked = false) =>
        new(path, size, chunked ? null : new string('a', 64), chunked ? 16 << 20 : null, chunked ? ["a"] : null);

    [Fact]
    public void The_most_an_app_can_keep_is_its_program_plus_its_big_data_when_it_carries_the_helper()
    {
        const long mb = 1L << 20;
        // The largest .wasm only (an app loads one build); big chunked files only count when helios-cache.js is in the bundle.
        var withHelper = Build(File_("wasm/a32.wasm", 40 * mb), File_("wasm/a64.wasm", 60 * mb), File_("app/helios-cache.js", 5000), File_("app/index.html", 900), File_("data/world.pak", 3000 * mb, chunked: true));
        Assert.Equal(60 * mb + 3000 * mb, KeptEstimate.MostKept(withHelper));
        Assert.Equal(40 * mb + 60 * mb + 5000 + 900 + 3000 * mb, KeptEstimate.AppSize(withHelper));

        var withoutHelper = Build(File_("wasm/a.wasm", 40 * mb), File_("data/world.pak", 3000 * mb, chunked: true));
        Assert.Equal(40 * mb, KeptEstimate.MostKept(withoutHelper));                  // nothing keeps the data, so it is not counted

        Assert.Null(KeptEstimate.MostKept(null));                                     // an app with no build of its own keeps nothing
        Assert.Null(KeptEstimate.AppSize(null));
        Assert.Equal("3.2 GB", KeptEstimate.Text(3_435_973_837));
        Assert.Equal("480 MB", KeptEstimate.Text(480 * mb));
        Assert.Equal("under 1 MB", KeptEstimate.Text(900_000));
    }

    [Fact]
    public async Task A_person_is_told_before_opening_an_app_that_can_keep_a_lot_and_not_otherwise()
    {
        var apps = LibraryHost(s => s.AddSingleton(new KeepWarning(100_000)));        // the test app's program is about 300 KB
        var admin = await SetUpAdminAsync();
        var folder = WriteBigBundle(Path.Combine(apps, "Big Bundle"));
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<!doctype html><html><head><title>Big</title></head><body>hello</body></html>");
        BundlePacker.Pack(folder, new PackRequest("Big Bundle", "1", "Tester", "MIT", "https://example.org/terms", "https://example.org/src",
            "app/index.html", [new PackBuild("wasm32", "app/module.wasm")], [], "app/NOTICES.txt"));
        var id = await AddBundleAppAsync(admin, "Big", folder);

        var page = await GetAsync(admin, $"/?appId={id}");
        Assert.Contains("This app can keep up to about", page);
        Assert.Contains("under 1 MB", page);                                           // the program, as the estimate says it

        // Nothing is kept when an admin has switched keeping off, so nothing is said.
        await SubmitAsync(admin, "/Admin", "/Admin?handler=SaveDownloads");
        Assert.DoesNotContain("This app can keep up to about", await GetAsync(admin, $"/?appId={id}"));
    }

    [Fact]
    public async Task An_app_below_the_warning_size_is_opened_without_a_word_about_it()
    {
        var apps = LibraryHost();                                                      // the default: from 1 GB
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        Assert.DoesNotContain("This app can keep up to about", await GetAsync(admin, $"/?appId={id}"));
    }

    [Fact]
    public async Task Manage_Library_shows_each_apps_size_what_it_can_keep_on_a_device_and_the_copies_kept_here()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = WriteBigBundle(Path.Combine(apps, "Big Bundle"));
        var id = await AddBundleAppAsync(admin, "Big", folder);
        var compression = _factory!.Services.GetRequiredService<AppCompression>();

        var before = await GetAsync(admin, "/Admin/Library");
        Assert.Contains("<th>Size</th>", before);
        Assert.Contains("kept on each device", before);
        Assert.DoesNotContain("of compressed copies here", before);

        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var baseUrl = frame[..frame.IndexOf("/app/", StringComparison.Ordinal)];
        await admin.SendAsync(Asking($"{baseUrl}/app/module.wasm", "br"));
        await compression.IdleAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("of compressed copies here", await GetAsync(admin, "/Admin/Library"));

        await SubmitAsync(admin, "/Admin", "/Admin?handler=SaveDownloads");           // keeping off: nothing is kept on devices, so that line goes
        Assert.DoesNotContain("kept on each device", await GetAsync(admin, "/Admin/Library"));
    }
}
