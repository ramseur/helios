// SPDX-License-Identifier: BUSL-1.1
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Helios.Tests.Integration;

/// <summary>
/// The portal's own CSS and scripts (plan W15, step 3): compressed once at build time, linked by an address that names the content that was built (so a new build means a new address
/// and nothing stale is ever shown), kept by the browser for a year at that address, and still public files.
/// </summary>
public sealed partial class PageTests
{
    private static string WwwrootFile(string relative) => Path.Combine(RepoRoot(), "src", "Helios.Host", "wwwroot", relative);

    private static async Task<HttpResponseMessage> Ask(HttpClient client, string url, string? acceptEncoding)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (acceptEncoding is not null) request.Headers.AcceptEncoding.ParseAdd(acceptEncoding);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    /// <summary>The sign-in page's link to the style sheet, for example /css/site.wnhovfgmh5.css.</summary>
    private async Task<string> LinkedStyleSheetAsync(HttpClient visitor)
    {
        var page = await GetAsync(visitor, "/Setup");
        var link = Regex.Match(page, "href=\"(/css/site\\.[a-z0-9]+\\.css)\"");
        Assert.True(link.Success, "the style sheet is linked by a name with its fingerprint in it");
        return link.Groups[1].Value;
    }

    [Fact]
    public async Task The_style_sheet_and_scripts_travel_compressed_to_a_browser_that_can_read_it_and_plain_to_one_that_cannot()
    {
        _staticAssetsAsBuilt = true;
        Host();
        var visitor = Browser();
        var onDisk = await File.ReadAllBytesAsync(WwwrootFile("css/site.css"));

        using var packed = await Ask(visitor, "/css/site.css", "gzip, br");
        Assert.Equal(HttpStatusCode.OK, packed.StatusCode);
        var coding = Assert.Single(packed.Content.Headers.ContentEncoding);
        Assert.Contains(coding, new[] { "gzip", "br" });
        Assert.Contains("Accept-Encoding", packed.Headers.Vary);                                      // a cache must not hand it to a browser that cannot read it
        var wire = await packed.Content.ReadAsByteArrayAsync();
        Assert.True(wire.Length < onDisk.Length / 3, $"{wire.Length} bytes on the wire for a {onDisk.Length} byte file");
        await using (var unpacked = coding == "gzip" ? (Stream)new GZipStream(new MemoryStream(wire), CompressionMode.Decompress) : new BrotliStream(new MemoryStream(wire), CompressionMode.Decompress))
        {
            var restored = new MemoryStream(); await unpacked.CopyToAsync(restored);
            Assert.Equal(onDisk, restored.ToArray());                                                  // exactly the file, byte for byte
        }

        using var plain = await Ask(visitor, "/css/site.css", null);
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
        Assert.Empty(plain.Content.Headers.ContentEncoding);
        Assert.Equal(onDisk, await plain.Content.ReadAsByteArrayAsync());

        foreach (var script in new[] { "launch.js", "app-storage.js", "prefs.js" })
        {
            using var s = await Ask(visitor, "/js/" + script, "gzip");
            Assert.Equal("gzip", Assert.Single(s.Content.Headers.ContentEncoding));
        }
    }

    [Fact]
    public async Task The_pages_link_each_file_by_a_name_that_belongs_to_the_content_that_was_built_so_a_new_build_means_a_new_address()
    {
        Host();
        var visitor = Browser();
        var link = await LinkedStyleSheetAsync(visitor);

        // The address is only ever served with the content it was made for: its fingerprint is in the build's own list of files together with the hash of that file.
        var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Helios.Host.staticwebassets.endpoints.json")));
        var wanted = "sha256-" + Convert.ToBase64String(SHA256.HashData(await File.ReadAllBytesAsync(WwwrootFile("css/site.css"))));
        var entries = manifest.RootElement.GetProperty("Endpoints").EnumerateArray().Where(e => "/" + e.GetProperty("Route").GetString() == link && e.GetProperty("AssetFile").GetString() == "css/site.css").ToList();
        var entry = Assert.Single(entries);
        var integrity = entry.GetProperty("EndpointProperties").EnumerateArray().Single(p => p.GetProperty("Name").GetString() == "integrity").GetProperty("Value").GetString();
        Assert.Equal(wanted, integrity);                                                               // this name is this file's content and nothing else

        using var linked = await Ask(visitor, link, "gzip");
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        Assert.Equal("gzip", Assert.Single(linked.Content.Headers.ContentEncoding));
    }

    [Fact]
    public async Task The_build_lets_a_browser_keep_the_fingerprinted_address_for_a_year_and_makes_it_check_the_plain_one()
    {
        // A development host answers every static file with "check first" so edits show at once; what a published host sends is what the build's own list says, which is read here.
        _staticAssetsAsBuilt = true;
        Host();
        var link = await LinkedStyleSheetAsync(Browser());
        var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Helios.Host.staticwebassets.endpoints.json")));
        string? CacheControl(string route) => manifest.RootElement.GetProperty("Endpoints").EnumerateArray()
            .Where(e => e.GetProperty("Route").GetString() == route && e.GetProperty("AssetFile").GetString() == "css/site.css")
            .Select(e => e.GetProperty("ResponseHeaders").EnumerateArray().Single(h => h.GetProperty("Name").GetString() == "Cache-Control").GetProperty("Value").GetString()).Single();

        Assert.Equal("max-age=31536000, immutable", CacheControl(link.TrimStart('/')));        // the address that names the built content: a year
        Assert.Equal("no-cache", CacheControl("css/site.css"));                                  // the plain address: check first (an ETag makes that a small 304)

        using var plain = await Ask(Browser(), "/css/site.css", "gzip");
        Assert.NotNull(plain.Headers.ETag);
        using var again = new HttpRequestMessage(HttpMethod.Get, "/css/site.css");
        again.Headers.IfNoneMatch.Add(plain.Headers.ETag);
        again.Headers.AcceptEncoding.ParseAdd("gzip");
        Assert.Equal(HttpStatusCode.NotModified, (await Browser().SendAsync(again)).StatusCode);
    }

    [Fact]
    public async Task The_portals_own_files_stay_public_and_outside_the_request_limit_but_nothing_else_under_their_paths_is()
    {
        var limited = Host().WithWebHostBuilder(b => b.UseSetting("Helios:RequestsPerMinute", "5"));
        _disposables.Add(limited);
        var visitor = limited.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        _disposables.Add(visitor);

        // Nobody is signed in and the limit is five a minute: forty files all come.
        for (var i = 0; i < 40; i++) Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync(i % 2 == 0 ? "/css/site.css" : "/js/site.js")).StatusCode);

        // A path under /css or /js that is not one of them is not served and is not public: it is handled like any other address, which for someone not signed in is the sign-in page.
        var missing = await visitor.GetAsync("/js/not-a-file.js");
        Assert.NotEqual(HttpStatusCode.OK, missing.StatusCode);
        var traversal = await visitor.GetAsync("/js/../appsettings.json");
        Assert.NotEqual(HttpStatusCode.OK, traversal.StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await visitor.GetAsync("/css/%2e%2e/appsettings.json")).StatusCode);
    }
}
