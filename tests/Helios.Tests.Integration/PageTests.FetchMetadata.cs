// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using Helios.Apps;
using Helios.Host.Network;

namespace Helios.Tests.Integration;

/// <summary>Resource isolation from the browser's Fetch Metadata headers on the portal and on the app address, plus the single decoding of the app path.</summary>
public sealed partial class PageTests
{
    [Theory]
    [InlineData(null, null, null, "POST", true)]                  // no headers (a script, an older browser): nothing is known, the other defences apply
    [InlineData("same-origin", "cors", "empty", "POST", true)]    // the portal's own page
    [InlineData("none", "navigate", "document", "GET", true)]     // typed or bookmarked
    [InlineData("cross-site", "navigate", "document", "GET", true)]   // a link from another site: a plain visit (the strict cookie is not sent)
    [InlineData("cross-site", "navigate", "document", "POST", false)] // a form posted from another site
    [InlineData("cross-site", "cors", "empty", "GET", false)]     // another site's script reading a page
    [InlineData("cross-site", "no-cors", "empty", "POST", false)]
    [InlineData("cross-site", "navigate", "iframe", "GET", false)]
    [InlineData("same-site", "cors", "empty", "GET", false)]      // another origin on this site, such as an app on another port
    [InlineData("same-site", "no-cors", "empty", "POST", false)]
    [InlineData("same-site", "navigate", "document", "GET", true)]
    public void The_resource_isolation_policy_allows_only_what_the_person_or_the_portals_own_pages_started(string? site, string? mode, string? dest, string method, bool allowed) =>
        Assert.Equal(allowed, FetchMetadataMiddleware.Allowed(site, mode, dest, method));

    private static HttpRequestMessage From(HttpMethod method, string url, string site, string mode, string dest)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("Sec-Fetch-Site", site);
        request.Headers.Add("Sec-Fetch-Mode", mode);
        request.Headers.Add("Sec-Fetch-Dest", dest);
        return request;
    }

    [Fact]
    public async Task Another_site_cannot_post_to_the_portal_or_read_its_pages_even_with_the_persons_cookie()
    {
        Host();
        var admin = await SetUpAdminAsync();

        // A request another site started is refused before anything else looks at it, and does nothing.
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(From(HttpMethod.Post, "/api/auth/logout", "cross-site", "no-cors", "empty"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(From(HttpMethod.Post, "/api/auth/logout", "same-site", "no-cors", "empty"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(From(HttpMethod.Get, "/Admin/Users", "same-site", "cors", "empty"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(From(HttpMethod.Get, "/Admin/Users", "cross-site", "navigate", "iframe"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/Admin/Users")).StatusCode);          // still signed in: the logout above did nothing

        // The portal's own pages, a typed address and a followed link still work.
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(From(HttpMethod.Get, "/Admin/Users", "same-origin", "navigate", "document"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(From(HttpMethod.Get, "/Admin/Users", "none", "navigate", "document"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(From(HttpMethod.Get, "/Admin/Users", "cross-site", "navigate", "document"))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.SendAsync(From(HttpMethod.Post, "/api/auth/logout", "same-origin", "cors", "empty"))).StatusCode);
    }

    [Fact]
    public async Task An_app_file_opened_as_a_page_of_its_own_is_refused_except_the_notices_but_loads_in_the_frame()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var id = await AddBundleAppAsync(admin, "Pixel", Path.Combine(apps, "Pixel Bundle"));
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var root = frame[..frame.IndexOf("index.html", StringComparison.Ordinal)];

        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(From(HttpMethod.Get, frame, "cross-site", "navigate", "iframe"))).StatusCode);   // the portal's frame
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(From(HttpMethod.Get, root + "module.wasm", "same-origin", "no-cors", "script"))).StatusCode);   // the app's own files
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(frame)).StatusCode);                                                           // no headers: a script, the token is the only check

        Assert.Equal(HttpStatusCode.NotFound, (await admin.SendAsync(From(HttpMethod.Get, frame, "none", "navigate", "document"))).StatusCode);              // a pasted or leaked address in a browser tab
        Assert.Equal(HttpStatusCode.NotFound, (await admin.SendAsync(From(HttpMethod.Get, root + "module.wasm", "none", "navigate", "document"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(From(HttpMethod.Get, root + "NOTICES.txt", "cross-site", "navigate", "document"))).StatusCode);   // the link on the Launch page
    }

    [Fact]
    public async Task A_file_name_that_really_contains_a_percent_code_is_served_by_its_own_name_not_decoded_twice()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = Path.Combine(apps, "Pixel Bundle");
        File.WriteAllText(Path.Combine(folder, "app", "odd%20name.txt"), "the file called odd%20name.txt");
        File.WriteAllText(Path.Combine(folder, "app", "odd name.txt"), "the file called odd name.txt");
        BundlePacker.Pack(folder, new PackRequest("Pixel Bundle", "v1", "Tester", "MIT", "https://example.org/terms", "https://example.org/src",
            "app/index.html", [new PackBuild("wasm32", "app/module.wasm")], [], "app/NOTICES.txt"));
        var id = await AddBundleAppAsync(admin, "Pixel", folder);
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var root = frame[..frame.IndexOf("index.html", StringComparison.Ordinal)];

        Assert.Equal("the file called odd%20name.txt", await admin.GetStringAsync(root + "odd%2520name.txt"));   // its name, encoded once
        Assert.Equal("the file called odd name.txt", await admin.GetStringAsync(root + "odd%20name.txt"));
    }

    [Fact]
    public async Task The_https_redirect_never_writes_a_host_name_that_is_not_a_plain_name_into_its_address()
    {
        var (middleware, _, reached) = NetworkSetup(true, configure: s => s.RedirectToHttps = true);
        var odd = Visit("192.168.1.30", host: "under_score.example:5000");

        await middleware.InvokeAsync(odd);

        Assert.Equal(400, odd.Response.StatusCode);
        Assert.False(reached());
        Assert.False(odd.Response.Headers.ContainsKey("Location"));
    }
}
