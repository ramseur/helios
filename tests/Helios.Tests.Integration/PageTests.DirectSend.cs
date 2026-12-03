// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Http.Headers;
using Helios.Apps;
using Helios.Host.Library;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>Three small things about serving an app's files (plan W15, after step 5): files are sent directly, a page is told when the build has no boot.json, and a big file's blocks that do not shrink leave one note.</summary>
public sealed partial class PageTests
{
    private static (string Name, string Value)[] H(params (string Name, string Value)[] headers) => headers;

    private sealed record Seen(HttpStatusCode Status, SortedDictionary<string, string> Headers, byte[] Body);

    private static async Task<Seen> SeenAsync(HttpClient client, HttpMethod method, string url, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, url);
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        using var response = await client.SendAsync(request);
        var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in response.Headers.Concat(response.Content.Headers)) if (!string.Equals(h.Key, "Date", StringComparison.OrdinalIgnoreCase)) all[h.Key] = string.Join(",", h.Value);
        return new Seen(response.StatusCode, all, await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>The same request sent so that the framework's own file result answers it (an <c>If-Unmodified-Since</c> far ahead is always true, so it changes nothing else).</summary>
    private static Task<Seen> ReferenceAsync(HttpClient client, HttpMethod method, string url, params (string Name, string Value)[] headers) =>
        SeenAsync(client, method, url, [.. headers, ("If-Unmodified-Since", "Fri, 01 Jan 2100 00:00:00 GMT")]);

    [Fact]
    public async Task A_file_sent_directly_answers_exactly_as_the_frameworks_file_result_does_for_every_ordinary_request()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = WriteBigBundle(Path.Combine(apps, "Big Bundle"));
        var id = await AddBundleAppAsync(admin, "Big", folder);
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var baseUrl = frame[..frame.IndexOf("/app/", StringComparison.Ordinal)];
        var compression = _factory!.Services.GetRequiredService<AppCompression>();
        await admin.SendAsync(Asking($"{baseUrl}/app/module.wasm", "br"));
        await admin.SendAsync(Asking($"{baseUrl}/app/game.js", "br"));
        await admin.SendAsync(Asking($"{baseUrl}/app/game.js", "gzip"));       // a copy is made in the background for each way of compressing that is asked for; ask for every one that is tried below
        await admin.SendAsync(Asking($"{baseUrl}/app/NOTICES.txt", "br"));
        await compression.IdleAsync(TimeSpan.FromSeconds(30));   // the compressed copies exist now, so both ways are tried

        foreach (var (file, accept) in new[] { ("app/data.bin", (string?)null), ("app/module.wasm", null), ("app/module.wasm", "br"), ("app/game.js", "gzip"), ("app/NOTICES.txt", "br"), ("app/photo.jpg", null) })
        {
            var url = $"{baseUrl}/{file}";
            var first = await SeenAsync(admin, HttpMethod.Get, url, accept is null ? [] : [("Accept-Encoding", accept)]);
            Assert.Equal(HttpStatusCode.OK, first.Status);
            var etag = first.Headers["ETag"];
            var modified = first.Headers["Last-Modified"];
            var when = DateTimeOffset.Parse(modified);
            string Http(DateTimeOffset t) => t.UtcDateTime.ToString("r");

            var conditions = new List<(string Name, string Value)[]>
            {
                H(),
                H(("If-None-Match", etag)),
                H(("If-None-Match", "\"nope\"")),
                H(("If-None-Match", "*")),
                H(("If-None-Match", "W/" + etag)),
                H(("If-None-Match", "\"nope\", " + etag)),
                H(("If-Modified-Since", modified)),
                H(("If-Modified-Since", Http(when.AddHours(-1)))),
                H(("If-Modified-Since", Http(when.AddHours(1)))),
                H(("If-Modified-Since", "Fri, 01 Jan 2100 00:00:00 GMT")),
                H(("If-Modified-Since", "not a date")),
                H(("If-None-Match", "\"nope\""), ("If-Modified-Since", modified)),    // a validator that does not match settles it: the date is ignored
                H(("If-None-Match", etag), ("If-Modified-Since", Http(when.AddHours(-1)))),
            };
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
                foreach (var condition in conditions)
                {
                    var headers = accept is null ? condition : [("Accept-Encoding", accept), .. condition];
                    var direct = await SeenAsync(admin, method, url, headers);
                    var reference = await ReferenceAsync(admin, method, url, headers);
                    var label = $"{method} {file} {accept} {string.Join(" ", condition.Select(c => c.Name + ": " + c.Value))}";
                    Assert.True(reference.Status == direct.Status, $"{label}: status {direct.Status}, the framework says {reference.Status}");
                    Assert.True(reference.Headers.Count == direct.Headers.Count && reference.Headers.All(h => direct.Headers.TryGetValue(h.Key, out var v) && v == h.Value),
                        $"{label}: headers differ:\n direct    {string.Join("; ", direct.Headers.Select(h => h.Key + "=" + h.Value))}\n framework {string.Join("; ", reference.Headers.Select(h => h.Key + "=" + h.Value))}");
                    Assert.Equal(reference.Body, direct.Body);
                }
        }

        // What is not the ordinary request is the framework's own answer: a range (and an If-Range that does not match) and a failed If-Match.
        var data = await File.ReadAllBytesAsync(Path.Combine(folder, "app", "data.bin"));
        var part = await admin.SendAsync(Asking($"{baseUrl}/app/data.bin", null, new RangeHeaderValue(5, 14)));
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(data[5..15], await part.Content.ReadAsByteArrayAsync());
        var mismatch = await SeenAsync(admin, HttpMethod.Get, $"{baseUrl}/app/data.bin", ("If-Match", "\"nope\""));
        Assert.Equal(HttpStatusCode.PreconditionFailed, mismatch.Status);
    }

    [Fact]
    public async Task A_file_that_disappears_after_a_direct_send_began_to_be_prepared_answers_a_clean_404_with_none_of_the_files_headers()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = WriteBigBundle(Path.Combine(apps, "Big Bundle"));
        var id = await AddBundleAppAsync(admin, "Big", folder);
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var baseUrl = frame[..frame.IndexOf("/app/", StringComparison.Ordinal)];
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"{baseUrl}/app/data.bin")).StatusCode);   // the grant now remembers the file
        File.Delete(Path.Combine(folder, "app", "data.bin"));
        var gone = await admin.GetAsync($"{baseUrl}/app/data.bin");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Null(gone.Headers.ETag);
        Assert.Null(gone.Content.Headers.LastModified);
        Assert.Empty(await gone.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"{baseUrl}/app/game.js")).StatusCode);    // the other files are untouched
    }

    /// <summary>A bundle whose page has a head (so the frame script can be put in it), with or without a <c>boot.json</c> beside it.</summary>
    private static string WritePageBundle(string folder, bool withBootList, IReadOnlyList<string>? arguments = null)
    {
        Directory.CreateDirectory(Path.Combine(folder, "app"));
        File.WriteAllBytes(Path.Combine(folder, "app", "module.wasm"), [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<html><head><title>page</title></head><body></body></html>");
        File.WriteAllText(Path.Combine(folder, "app", "NOTICES.txt"), "Test bundle: MIT");
        if (withBootList) File.WriteAllText(Path.Combine(folder, "app", "boot.json"), "{\"v\":1,\"blockSize\":4194304,\"files\":{}}");
        var report = BundlePacker.Pack(folder, new PackRequest("Page Bundle", "1", "Tester", "MIT", "https://example.org/terms", "https://example.org/src",
            "app/index.html", [new PackBuild("wasm32", "app/module.wasm")], [], "app/NOTICES.txt", Arguments: arguments));
        Assert.True(report.IsValid);
        return folder;
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task The_entry_page_says_the_build_has_no_boot_list_only_when_it_has_none(bool withBootList, bool saysNone)
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = WritePageBundle(Path.Combine(apps, "Page Bundle"), withBootList);
        var id = await AddBundleAppAsync(admin, "Page", folder);
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var page = await admin.GetStringAsync(frame);
        Assert.Contains("__heliosFrames", page);                                      // the frame script is there either way
        Assert.Equal(saysNone, page.Contains("__heliosNoBoot=1", StringComparison.Ordinal));
        if (withBootList) Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(frame[..frame.LastIndexOf('/')] + "/boot.json")).StatusCode);
    }

    [Fact]
    public async Task The_entry_page_carries_the_builds_start_up_arguments_and_an_app_without_them_gets_none()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var withFolder = WritePageBundle(Path.Combine(apps, "With Args"), withBootList: false, ["-set", "basedir", "/data", "</script>"]);
        var review = await SaveAppAsync(admin, ("Name", "With"), ("Category", "App"), ("FolderPath", withFolder), ("UseAppFolder", "true"), ("Operator", "true"));   // saving without approving shows the build and its fingerprint
        var shown = WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(await review.Content.ReadAsStringAsync(), "<[^>]+>", ""));   // tags off first, then the text decoded (an argument may look like a tag)
        Assert.Contains("Start-up arguments from the build: -set basedir /data </script>", shown);   // the admin sees them before approving
        var with = await AddBundleAppAsync(admin, "With", withFolder);
        var without = await AddBundleAppAsync(admin, "Without", WritePageBundle(Path.Combine(apps, "No Args"), withBootList: false));

        var page = await admin.GetStringAsync(await FrameUrlAsync(admin, await OpenAppAsync(admin, with)));
        Assert.Contains("self.__heliosArgs=[\"-set\",\"basedir\",\"/data\",\"\\u003C/script\\u003E\"];", page);   // in order, and a value cannot close the script
        Assert.Contains("__heliosFrames", page);                                                                          // beside the frame script, not instead of it

        var plain = await admin.GetStringAsync(await FrameUrlAsync(admin, await OpenAppAsync(admin, without)));
        Assert.DoesNotContain("__heliosArgs", plain);
    }

    [Fact]
    public async Task Blocks_that_do_not_shrink_leave_one_note_for_the_file_not_a_file_each_and_are_not_tried_again()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = WriteBigBundle(Path.Combine(apps, "Big Bundle"));
        var id = await AddBundleAppAsync(admin, "Big", folder);
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var baseUrl = frame[..frame.IndexOf("/app/", StringComparison.Ordinal)];
        var noise = await File.ReadAllBytesAsync(Path.Combine(folder, "app", "noise.bin"));   // 200,000 bytes of noise: three whole blocks of 65,536 and a short one
        const int size = 65536;

        for (var pass = 0; pass < 2; pass++)
            for (var n = 0; n < 4; n++)
            {
                var r = await admin.SendAsync(Asking($"{baseUrl}/app/noise.bin?helios-block={n}&helios-size={size}", "br"));
                Assert.Empty(r.Content.Headers.ContentEncoding);
                Assert.Equal(noise[(n * size)..Math.Min((n + 1) * size, noise.Length)], await r.Content.ReadAsByteArrayAsync());
            }

        var notes = Directory.EnumerateFiles(_dir, "*.none", SearchOption.AllDirectories).ToList();
        Assert.Single(notes);                                                          // one note for the file, not one empty file for each of its four blocks
        Assert.Equal(1, new FileInfo(notes[0]).Length);                                // four blocks, one byte of bits
        Assert.Equal(0b1111, File.ReadAllBytes(notes[0])[0]);
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp", SearchOption.AllDirectories));

        // A block that does shrink is still compressed, and the note does not touch it.
        var data = await File.ReadAllBytesAsync(Path.Combine(folder, "app", "data.bin"));
        var packed = await admin.SendAsync(Asking($"{baseUrl}/app/data.bin?helios-block=0&helios-size={size}", "br"));
        Assert.Equal("br", Assert.Single(packed.Content.Headers.ContentEncoding));
        Assert.Equal(data[..size], Decode(await packed.Content.ReadAsByteArrayAsync(), "br"));
        Assert.Single(Directory.EnumerateFiles(_dir, "*.none", SearchOption.AllDirectories));

        // The notes are not copies: the folder's size and count are of compressed bytes only.
        var usage = _factory!.Services.GetRequiredService<AppCompression>().Usage();
        Assert.Equal(1, usage.Files);
    }

    [Fact]
    public async Task The_launch_page_shows_how_far_getting_ready_has_got_and_says_so_when_the_device_is_low_on_room()
    {
        Host();
        var admin = await SetUpAdminAsync();
        var js = await admin.GetStringAsync("/js/launch.js");
        Assert.Contains("data.type === 'starting'", js);
        Assert.Contains("data.type === 'started'", js);
        Assert.Contains("data.type === 'low-room'", js);
        Assert.Contains("'Starting...' + (state.ahead ? ' ' + aheadText() : '')", js);                // the bar says how far it is while starting
        Assert.Contains("if (state.ahead && Date.now() - state.ahead.at < 10000) { armSlowTimer(); return; }", js);   // and an app that is getting ready and moving is not called slow
        Assert.Contains("'Room left on this device'", js);                                             // the storage table says when little is left
        Assert.Contains("room < 1073741824", js);                                                      // below 1 GB, by the browser's own estimate
        // Only plain numbers inside sane limits are believed from the app's page.
        Assert.Contains("all > 1e14", js);
        Assert.Contains("left < 1e15", js);
    }
}
