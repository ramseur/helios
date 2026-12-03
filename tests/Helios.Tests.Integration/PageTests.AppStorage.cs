// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Text.Json;

namespace Helios.Tests.Integration;

/// <summary>The storage rows of the Settings panel (plan W14): what an app keeps in this browser, read from the app's own address without starting the app.</summary>
public sealed partial class PageTests
{
    private static async Task<JsonElement> StorageAddressAsync(HttpClient person, int appId) =>
        JsonDocument.Parse(await GetAsync(person, $"/?handler=Storage&appId={appId}")).RootElement.Clone();

    [Fact]
    public async Task The_Settings_panel_has_the_storage_rows_and_the_script_that_fills_them()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var id = await AddSmallBundleAppAsync(admin, apps, "Big");

        var page = await GetAsync(admin, $"/?appId={id}");
        Assert.Contains("What Big keeps in this browser", page);
        foreach (var title in new[] { "<td>Total</td>", "<td>Cache</td>", "<td>App data</td>", "<td>Keep it</td>" }) Assert.Contains(title, page);   // one short title for each part, as in the design
        foreach (var cell in new[] { "store-total", "store-kept", "store-data", "store-persist" }) Assert.Contains($"data-role=\"{cell}\"", page);
        Assert.Contains("data-role=\"store-table\" hidden", page);                // nothing is shown until the app's address has answered
        Assert.Contains("View permissions and data stored across sites", page);   // where the browser keeps it
        Assert.Contains("/js/app-storage.", page);
        Assert.DoesNotContain("<iframe", page);                                   // no frame is made until the panel is opened (the script makes it)
        Assert.Contains("frame-src http://127.0.0.1", Response(await admin.GetAsync($"/?appId={id}")));   // the page may frame the app's address, and nothing else is added

        var script = await GetAsync(admin, "/js/app-storage.js");
        Assert.Contains("handler=Storage", script);
        Assert.Contains("e.source !== s.frame.contentWindow || e.origin !== s.origin", script);   // only the hidden frame, and only from the app's address
        Assert.Contains("'clear-all'", script);
        Assert.Contains("'clear-kept'", script);
        Assert.Contains("'clear-data'", script);                                  // the app's own data has its own Erase
        Assert.Contains("Yes, erase everything", script);                         // Erase everything and the app's own Erase ask first, in the row
        Assert.Contains("Yes, erase it", script);
        Assert.DoesNotContain("Yes, clear it", script);                           // Clear only removes the cache, loses nothing the person made, so it does not ask
        Assert.Contains("'Erase everything', function () { s.confirm = 'erase'; s.done = null; draw(); }, 'danger')", script);   // Erase everything is the red button
        Assert.DoesNotContain("size(own), function () { s.confirm = 'erase-data'; s.done = null; draw(); }, 'danger')", script);   // the app's own Erase is the plain one
        Assert.DoesNotContain("innerHTML", script);                               // text is only ever set as text
        Assert.DoesNotContain("localStorage", script);
    }

    private static string Response(HttpResponseMessage r) => r.Headers.TryGetValues("Content-Security-Policy", out var v) ? string.Join(" ", v) : "";

    [Fact]
    public async Task A_settings_token_opens_the_storage_page_and_nothing_else_and_needs_no_session()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var id = await AddSmallBundleAppAsync(admin, apps, "Big");

        var address = await StorageAddressAsync(admin, id);                       // no session: the app was never opened
        var url = address.GetProperty("url").GetString()!;
        Assert.EndsWith("/helios-storage", url);
        Assert.True(address.GetProperty("shared").GetBoolean());                  // no app ports in this test host: the address is shared, and the panel says so

        var page = await admin.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("navigator.storage", html);
        Assert.Contains("clear-all", html);
        Assert.Contains("clear-data", html);
        Assert.Contains("k.indexOf('helios-')===0", html);                       // what counts as kept by Helios is only its own stores, so Clear can free exactly what the Cache row says
        Assert.DoesNotContain("requestAnimationFrame", html);                     // none of the frame counting, memory or wasm-keeping parts
        Assert.DoesNotContain("measureUserAgentSpecificMemory", html);
        Assert.DoesNotContain("<iframe", html);
        var policy = string.Join(" ", page.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'none'", policy);
        Assert.Contains("frame-ancestors http://localhost", policy);              // only the portal may frame it
        Assert.Equal("no-store", page.Headers.CacheControl?.ToString());

        // It opens that one page and nothing else: not an app file, not build.json, not a hidden file, not the entry page, not the notices, not a made-up page.
        var token = url[..url.LastIndexOf('/')];
        foreach (var other in new[] { "app/index.html", "app/module.wasm", "build.json", ".helios/build.json", "app/NOTICES.txt", "", "helios-storage/x", "Helios-Storage", "..%2f" })
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{token}/{other}")).StatusCode);

        // The portal's own host never serves it, a made-up or damaged token gets nothing, and a page of its own (not a frame) is refused.
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(url.Replace("http://127.0.0.1", "http://localhost"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(url.Replace("/t/", "/t/x"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("http://127.0.0.1/t/not-a-token/helios-storage")).StatusCode);
        var asPage = new HttpRequestMessage(HttpMethod.Get, url);
        asPage.Headers.Add("Sec-Fetch-Dest", "document");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.SendAsync(asPage)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.SendAsync(new HttpRequestMessage(HttpMethod.Post, url))).StatusCode);

        // The two kinds of token are not interchangeable: a launch token does not open the storage page, and a settings token does not open the app.
        var session = await OpenAppAsync(admin, id);
        var frame = await FrameUrlAsync(admin, session);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(frame)).StatusCode);
        var launchToken = frame[..frame.IndexOf("/app/", StringComparison.Ordinal)];
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{launchToken}/helios-storage")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{token}/app/index.html")).StatusCode);
    }

    [Fact]
    public async Task The_storage_address_is_given_only_to_someone_who_has_stated_they_own_or_license_the_app()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var member = await AddMemberAsync(admin);
        var id = await AddSmallBundleAppAsync(admin, apps, "Big");

        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync($"/?handler=Storage&appId={id}")).StatusCode);   // no statement yet
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync("/?handler=Storage&appId=99999")).StatusCode);     // no such app
        await StateAsync(member, id);
        Assert.EndsWith("/helios-storage", (await StorageAddressAsync(member, id)).GetProperty("url").GetString());

        // A person's token is for that person: once the statement is withdrawn the page stops answering at once.
        var url = (await StorageAddressAsync(member, id)).GetProperty("url").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync(url)).StatusCode);
        var friendId = await UserIdAsync("friend");
        var statementId = (await StatementsAsync()).Single(s => s.UserId == friendId).Id;
        await SubmitAsync(admin, $"/Admin/Library/Statements?id={id}", $"/Admin/Library/Statements?id={id}&handler=Revoke&statementId={statementId}");
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(url)).StatusCode);
    }
}
