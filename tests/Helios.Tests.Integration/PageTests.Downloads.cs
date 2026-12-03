// SPDX-License-Identifier: BUSL-1.1
using System.Text;
using Helios.Apps;
using Helios.Host.Library;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>What is kept for faster starts, where it can be seen and cleared, and the admin's switch (plan: big apps, steps 2 to 3).</summary>
public sealed partial class PageTests
{
    private async Task<(HttpClient Admin, int Id, string Folder, string BaseUrl)> OpenBigAppAsync()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = WriteBigBundle(Path.Combine(apps, "Big Bundle"));
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<!doctype html><html><head><title>Big</title></head><body>hello</body></html>");
        BundlePacker.Pack(folder, new PackRequest("Big Bundle", "1", "Tester", "MIT", "https://example.org/terms", "https://example.org/src",
            "app/index.html", [new PackBuild("wasm32", "app/module.wasm")], [], "app/NOTICES.txt"));
        var id = await AddBundleAppAsync(admin, "Big", folder);
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        return (admin, id, folder, frame[..frame.IndexOf("/app/", StringComparison.Ordinal)]);
    }

    [Fact]
    public void The_scripts_report_what_is_kept_and_clear_only_what_helios_keeps_when_the_page_around_the_app_asks()
    {
        var script = FrameProbe.Script;
        Assert.Contains("usageDetails.caches", script);                              // how much of the storage is the cache
        Assert.Contains("type!=='clear-kept'", script);
        Assert.Contains("e.source!==parent", script);                                // only the portal frame may ask
        Assert.Contains("k.indexOf('helios-')===0", script);                         // only stores Helios and helios-cache.js made, never an app's own
        Assert.Contains("type:'cleared'", script);
        Assert.Contains("getDirectoryHandle('helios-cache')", script);                  // what helios-cache.js keeps in the Origin Private File System counts toward the number
        Assert.Contains("removeEntry('helios-cache',{recursive:true})", script);         // and is removed too
        Assert.Contains("localStorage.removeItem('helios-boot')", script);                 // and the list of what starting needs
        Assert.Contains("BroadcastChannel('helios-cache-release')", script);             // after asking the helper's worker to let go of its files

        // Erase everything: the whole of this address's storage, asked for only by the portal frame (the Launch page asks twice first).
        Assert.Contains("e.data.type!=='clear-all'", script);
        Assert.Contains("indexedDB.databases()", script);                                  // IndexedDB, where an app's saves usually are
        Assert.Contains("navigator.serviceWorker.getRegistrations()", script);
        Assert.Contains("w.localStorage.clear();w.sessionStorage.clear()", script);
        Assert.Contains("type:'cleared-all'", script);
        Assert.True(script.IndexOf("release().then(function(){return Promise.all([soft(idb)", StringComparison.Ordinal) > 0, "the helper's worker lets go of its files before they are removed");

        var page = Encoding.UTF8.GetBytes("<html><head></head></html>");
        var off = Encoding.UTF8.GetString(FrameProbe.Inject(page, KeepKey, keepOff: true)!);
        Assert.Contains(FrameProbe.KeepOffScript, off);                              // the flag helios-cache.js looks at
        Assert.DoesNotContain("__heliosKeep=1", off);                                // and nothing that keeps a download
        Assert.Contains("__heliosKeep=1", Encoding.UTF8.GetString(FrameProbe.Inject(page, KeepKey)!));
    }

    [Fact]
    public async Task The_admin_overview_shows_what_is_kept_and_clears_it_and_only_admins_can()
    {
        var (admin, _, folder, baseUrl) = await OpenBigAppAsync();
        var compression = _factory!.Services.GetRequiredService<AppCompression>();
        await admin.SendAsync(Asking($"{baseUrl}/app/module.wasm", "br"));
        await compression.IdleAsync(TimeSpan.FromSeconds(30));
        Assert.True(compression.Usage().Bytes > 0);

        var page = await GetAsync(admin, "/Admin");
        Assert.Contains("Saved downloads", page);
        Assert.Contains("Compressed copies on this computer", page);
        Assert.Contains("1 file", page);

        var cleared = await SubmitAsync(admin, "/Admin", "/Admin?handler=ClearCopies");
        Assert.Equal(System.Net.HttpStatusCode.Redirect, cleared.StatusCode);
        Assert.Equal((0L, 0), compression.Usage());
        Assert.Contains("Cleared the compressed copies", await GetAsync(admin, "/Admin/Audit"));

        // What it made is made again as the app asks.
        await admin.SendAsync(Asking($"{baseUrl}/app/module.wasm", "br"));
        await compression.IdleAsync(TimeSpan.FromSeconds(30));
        Assert.True(compression.Usage().Bytes > 0);
        Assert.Empty(Directory.EnumerateFiles(folder, "*.br", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Removing_an_app_removes_its_compressed_copies()
    {
        var (admin, id, folder, baseUrl) = await OpenBigAppAsync();
        var compression = _factory!.Services.GetRequiredService<AppCompression>();
        await admin.SendAsync(Asking($"{baseUrl}/app/module.wasm", "br"));
        await compression.IdleAsync(TimeSpan.FromSeconds(30));
        Assert.True(compression.Usage().Bytes > 0);

        var removed = await SubmitAsync(admin, "/Admin/Library", $"/Admin/Library?handler=Remove&id={id}");
        Assert.Equal(System.Net.HttpStatusCode.Redirect, removed.StatusCode);
        Assert.Equal(0L, compression.Usage().Bytes);
        Assert.True(File.Exists(Path.Combine(folder, "app", "module.wasm")));   // the app's own files are never touched
    }

    [Fact]
    public async Task The_admins_switch_stops_browsers_keeping_downloads_and_turns_back_on()
    {
        var (admin, _, _, baseUrl) = await OpenBigAppAsync();
        var entry = $"{baseUrl}/app/index.html";
        Assert.Contains("__heliosKeep=1", await admin.GetStringAsync(entry));                   // on by default
        Assert.Contains("checked", System.Text.RegularExpressions.Regex.Match(await GetAsync(admin, "/Admin"), "<input[^>]*name=\"keepInBrowsers\"[^>]*>").Value);

        await SubmitAsync(admin, "/Admin", "/Admin?handler=SaveDownloads");                    // an unticked box sends nothing
        var off = await admin.GetStringAsync(entry);
        Assert.Contains(FrameProbe.KeepOffScript, off);
        Assert.DoesNotContain("__heliosKeep=1", off);
        Assert.DoesNotContain("checked", System.Text.RegularExpressions.Regex.Match(await GetAsync(admin, "/Admin"), "<input[^>]*name=\"keepInBrowsers\"[^>]*>").Value);
        Assert.Contains("Stopped browsers keeping downloads", await GetAsync(admin, "/Admin/Audit"));
        Assert.Contains("\"keepInBrowsers\": false", File.ReadAllText(Path.Combine(_factory!.Services.GetRequiredService<Helios.Host.HostInfo>().DataFolder, "downloads.json")));

        await SubmitAsync(admin, "/Admin", "/Admin?handler=SaveDownloads", ("keepInBrowsers", "true"));
        Assert.Contains("__heliosKeep=1", await admin.GetStringAsync(entry));
    }

    [Fact]
    public async Task Only_an_admin_can_clear_the_copies_or_change_the_switch()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);
        Assert.NotEqual(System.Net.HttpStatusCode.OK, (await member.PostAsync("/Admin?handler=ClearCopies", new StringContent(""))).StatusCode);
        Assert.NotEqual(System.Net.HttpStatusCode.OK, (await member.PostAsync("/Admin?handler=SaveDownloads", new StringContent(""))).StatusCode);
    }
}
