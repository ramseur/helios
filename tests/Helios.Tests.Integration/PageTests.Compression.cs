// SPDX-License-Identifier: BUSL-1.1
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Helios.Apps;
using Helios.Host.Library;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>An app's whole-file downloads go out compressed once a checked copy exists, and never when a range is asked for (plan: big apps, step 2).</summary>
public sealed partial class PageTests
{
    /// <summary>A bundle with a large WebAssembly file (a valid header and one big custom section of repeating bytes) and a large script, so both compress well.</summary>
    private static string WriteBigBundle(string folder)
    {
        Directory.CreateDirectory(Path.Combine(folder, "app"));
        var payload = new byte[300_000];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 251 < 200 ? 7 : i % 251);
        var section = new List<byte> { 1, (byte)'x' };
        section.AddRange(payload);
        var module = new List<byte> { 0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00, 0x00 };
        var size = section.Count;
        while (size >= 0x80) { module.Add((byte)(size | 0x80)); size >>= 7; }
        module.Add((byte)size);
        module.AddRange(section);
        File.WriteAllBytes(Path.Combine(folder, "app", "module.wasm"), module.ToArray());
        File.WriteAllText(Path.Combine(folder, "app", "game.js"), string.Concat(Enumerable.Range(0, 20_000).Select(i => $"function f{i % 50}(a){{return a+{i % 7};}}\n")));
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<title>big</title>");
        File.WriteAllText(Path.Combine(folder, "app", "NOTICES.txt"), "Test bundle: MIT");
        File.WriteAllBytes(Path.Combine(folder, "app", "data.bin"), Enumerable.Range(0, 300_000).Select(i => (byte)(i / 1000 % 13)).ToArray());     // big, compresses well, read in blocks
        var noise = new byte[200_000];
        new Random(5).NextBytes(noise);
        File.WriteAllBytes(Path.Combine(folder, "app", "noise.bin"), noise);                                                                      // big, does not compress
        File.WriteAllBytes(Path.Combine(folder, "app", "photo.jpg"), new byte[5000]);   // a kind that is never compressed
        var report = BundlePacker.Pack(folder, new PackRequest("Big Bundle", "1", "Tester", "MIT", "https://example.org/terms", "https://example.org/src",
            "app/index.html", [new PackBuild("wasm32", "app/module.wasm")], [], "app/NOTICES.txt"));
        Assert.True(report.IsValid);
        return folder;
    }

    private static HttpRequestMessage Asking(string url, string? encoding, RangeHeaderValue? range = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = range } };
        if (encoding is not null) request.Headers.TryAddWithoutValidation("Accept-Encoding", encoding);
        return request;
    }

    private static byte[] Decode(byte[] body, string coding)
    {
        using var source = new MemoryStream(body);
        using Stream decoded = coding == "br" ? new BrotliStream(source, CompressionMode.Decompress) : new GZipStream(source, CompressionMode.Decompress);
        using var result = new MemoryStream();
        decoded.CopyTo(result);
        return result.ToArray();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("identity", null)]
    [InlineData("gzip, deflate", "gzip")]
    [InlineData("gzip, deflate, br", "br")]
    [InlineData("gzip, deflate, br, zstd", "br")]
    [InlineData("br;q=0, gzip", "gzip")]
    [InlineData("gzip;q=0, br;q=0", null)]
    [InlineData("*", "br")]
    [InlineData("*;q=0", null)]
    [InlineData("BR", "br")]
    [InlineData("deflate", null)]
    public void The_encoding_is_chosen_from_what_the_browser_says_it_can_read(string? header, string? expected) =>
        Assert.Equal(expected, AppCompression.Choose(header));

    [Fact]
    public async Task A_big_module_and_script_go_out_compressed_once_a_checked_copy_exists_and_decode_to_the_exact_file()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = WriteBigBundle(Path.Combine(apps, "Big Bundle"));
        var id = await AddBundleAppAsync(admin, "Big", folder);
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var baseUrl = frame[..frame.IndexOf("/app/", StringComparison.Ordinal)];
        var compression = _factory!.Services.GetRequiredService<AppCompression>();

        foreach (var (file, coding) in new[] { ("app/module.wasm", "br"), ("app/game.js", "br"), ("app/module.wasm", "gzip") })
        {
            var original = await File.ReadAllBytesAsync(Path.Combine(folder, file.Replace('/', Path.DirectorySeparatorChar)));
            var url = $"{baseUrl}/{file}";

            // First ask: answered as the file is, and a copy is made in the background.
            var first = await admin.SendAsync(Asking(url, coding));
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Empty(first.Content.Headers.ContentEncoding);
            Assert.Equal(original, await first.Content.ReadAsByteArrayAsync());
            Assert.Contains("Accept-Encoding", first.Headers.Vary);
            await compression.IdleAsync(TimeSpan.FromSeconds(30));

            // Now: the checked copy, with its own ETag, the same type, and the isolation headers unchanged.
            var packed = await admin.SendAsync(Asking(url, coding));
            Assert.Equal(HttpStatusCode.OK, packed.StatusCode);
            Assert.Equal(coding, Assert.Single(packed.Content.Headers.ContentEncoding));
            Assert.Contains("Accept-Encoding", packed.Headers.Vary);
            Assert.Equal(first.Content.Headers.ContentType, packed.Content.Headers.ContentType);
            Assert.Equal("require-corp", packed.Headers.GetValues("Cross-Origin-Embedder-Policy").Single());
            Assert.Contains("'self'", string.Join(' ', packed.Headers.GetValues("Content-Security-Policy")));
            Assert.NotEqual(first.Headers.ETag, packed.Headers.ETag);
            var body = await packed.Content.ReadAsByteArrayAsync();
            Assert.True(body.Length < original.Length / 4, $"{file} {coding}: {body.Length} of {original.Length}");
            Assert.Equal(original, Decode(body, coding));

            // A browser that already holds this copy is told so.
            var again = Asking(url, coding);
            again.Headers.IfNoneMatch.Add(packed.Headers.ETag!);
            Assert.Equal(HttpStatusCode.NotModified, (await admin.SendAsync(again)).StatusCode);
        }
    }

    [Fact]
    public async Task A_browser_that_cannot_read_a_coding_a_range_request_and_other_kinds_of_file_get_the_file_as_it_is()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = WriteBigBundle(Path.Combine(apps, "Big Bundle"));
        var id = await AddBundleAppAsync(admin, "Big", folder);
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var baseUrl = frame[..frame.IndexOf("/app/", StringComparison.Ordinal)];
        var compression = _factory!.Services.GetRequiredService<AppCompression>();
        var wasm = $"{baseUrl}/app/module.wasm";
        var original = await File.ReadAllBytesAsync(Path.Combine(folder, "app", "module.wasm"));

        await admin.SendAsync(Asking(wasm, "br"));
        await compression.IdleAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("br", Assert.Single((await admin.SendAsync(Asking(wasm, "br"))).Content.Headers.ContentEncoding));   // the copy exists

        foreach (var header in new string?[] { null, "identity", "deflate", "br;q=0, gzip;q=0" })
        {
            var plain = await admin.SendAsync(Asking(wasm, header));
            Assert.Empty(plain.Content.Headers.ContentEncoding);
            Assert.Equal(original, await plain.Content.ReadAsByteArrayAsync());
        }

        // A range is answered from the file itself, never from the compressed copy.
        var part = await admin.SendAsync(Asking(wasm, "br", new RangeHeaderValue(10, 19)));
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Empty(part.Content.Headers.ContentEncoding);
        Assert.Equal(original[10..20], await part.Content.ReadAsByteArrayAsync());

        // A small page and a picture are never compressed: the first is under the size worth it, the second is not a kind that compresses.
        foreach (var file in new[] { "app/NOTICES.txt", "app/photo.jpg" })
        {
            await admin.SendAsync(Asking($"{baseUrl}/{file}", "br"));
            await compression.IdleAsync(TimeSpan.FromSeconds(10));
            var r = await admin.SendAsync(Asking($"{baseUrl}/{file}", "br"));
            Assert.Empty(r.Content.Headers.ContentEncoding);
        }

        // The compressed copies sit in the data folder, never in the app's folder, so the approved build is untouched.
        Assert.Empty(Directory.EnumerateFiles(folder, "*.br", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(folder, "*.gz", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_block_of_a_big_file_is_a_whole_answer_that_is_compressed_when_it_shrinks_and_unpacks_to_exactly_those_bytes()
    {
        var apps = LibraryHost();
        var admin = await SetUpAdminAsync();
        var folder = WriteBigBundle(Path.Combine(apps, "Big Bundle"));
        var id = await AddBundleAppAsync(admin, "Big", folder);
        var frame = await FrameUrlAsync(admin, await OpenAppAsync(admin, id));
        var baseUrl = frame[..frame.IndexOf("/app/", StringComparison.Ordinal)];
        var data = await File.ReadAllBytesAsync(Path.Combine(folder, "app", "data.bin"));
        const int size = 65536;
        string Block(int n, string file = "data.bin", string extra = "") => $"{baseUrl}/app/{file}?helios-block={n}&helios-size={size}{extra}";

        foreach (var coding in new[] { "br", "gzip" })
            foreach (var n in new[] { 0, 2, 4 })   // 4 is the short last block: 300,000 = 4 x 65,536 + 37,856
            {
                var expected = data[(n * size)..Math.Min((n + 1) * size, data.Length)];
                for (var pass = 0; pass < 2; pass++)   // the second pass is answered from the stored copy
                {
                    var r = await admin.SendAsync(Asking(Block(n), coding));
                    Assert.Equal(HttpStatusCode.OK, r.StatusCode);                                  // a whole answer, never 206
                    Assert.Equal(coding, Assert.Single(r.Content.Headers.ContentEncoding));
                    Assert.Contains("Accept-Encoding", r.Headers.Vary);
                    var body = await r.Content.ReadAsByteArrayAsync();
                    Assert.True(body.Length < expected.Length / 4);
                    Assert.Equal(expected, Decode(body, coding));
                }
            }

        // Not compressed when the browser cannot read it, when the block does not shrink, or for a one-byte-short check of the plain bytes.
        var plain = await admin.SendAsync(Asking(Block(1), null));
        Assert.Empty(plain.Content.Headers.ContentEncoding);
        Assert.Equal(data[size..(2 * size)], await plain.Content.ReadAsByteArrayAsync());
        var noise = await File.ReadAllBytesAsync(Path.Combine(folder, "app", "noise.bin"));
        var random = await admin.SendAsync(Asking(Block(1, "noise.bin"), "br"));
        Assert.Empty(random.Content.Headers.ContentEncoding);
        Assert.Equal(noise[size..(2 * size)], await random.Content.ReadAsByteArrayAsync());

        // The file's own ETag, when given, must still be the file's; a changed file is refused rather than answered with mixed bytes.
        var etag = (await admin.SendAsync(Asking($"{baseUrl}/app/data.bin", "identity"))).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(Asking(Block(0, extra: "&helios-etag=" + Uri.EscapeDataString(etag)), "br"))).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await admin.SendAsync(Asking(Block(0, extra: "&helios-etag=" + Uri.EscapeDataString("\"0-0\"")), "br"))).StatusCode);

        // Bad asks are refused: a block past the end, a size outside 64 KB to 32 MB, no number, a range as well, and anything but GET.
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, (await admin.SendAsync(Asking(Block(5), "br"))).StatusCode);
        foreach (var bad in new[] { $"{baseUrl}/app/data.bin?helios-block=0&helios-size=100", $"{baseUrl}/app/data.bin?helios-block=0&helios-size=999999999",
                     $"{baseUrl}/app/data.bin?helios-block=x&helios-size={size}", $"{baseUrl}/app/data.bin?helios-block=-1&helios-size={size}", $"{baseUrl}/app/data.bin?helios-block=0" })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(Asking(bad, "br"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(Asking(Block(0), "br", new RangeHeaderValue(0, 9)))).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await admin.PostAsync(Block(0), new StringContent(""))).StatusCode);

        // Only files the build lists are reachable this way, as ever: a file that is not part of it is not found, whatever the query says.
        Assert.Equal(HttpStatusCode.NotFound, (await admin.SendAsync(Asking($"{baseUrl}/build.json?helios-block=0&helios-size={size}", "br"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.SendAsync(Asking($"{baseUrl}/app/missing.bin?helios-block=0&helios-size={size}", "br"))).StatusCode);
    }
}
