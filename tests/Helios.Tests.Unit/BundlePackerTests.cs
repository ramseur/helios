// SPDX-License-Identifier: BUSL-1.1
using System.Text;
using Helios.Apps;

namespace Helios.Tests.Unit;

/// <summary>Writes build.json for a folder that holds a ready-made web app, so a third party's prebuilt WebAssembly app can be served as published.</summary>
public sealed class BundlePackerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-pack-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    private static readonly byte[] Wasm = [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00];

    private void Files(string pageText = "<title>x</title>")
    {
        Directory.CreateDirectory(Path.Combine(_dir, "app"));
        File.WriteAllBytes(Path.Combine(_dir, "app", "module.wasm"), Wasm);
        File.WriteAllText(Path.Combine(_dir, "app", "index.html"), pageText);
        File.WriteAllText(Path.Combine(_dir, "app", "NOTICES.txt"), "Example: MIT");
    }

    private static PackRequest Request(string? notices = "app/NOTICES.txt", string license = "MIT") => new(
        Name: "Example", Version: "1.0", Publisher: "Someone", License: license,
        TermsUrl: "https://example.org/terms", SourceUrl: "https://example.org/source",
        Entry: "app/index.html", Builds: [new PackBuild("wasm32", "app/module.wasm")], Network: [], Notices: notices);

    [Fact]
    public void A_folder_with_a_web_app_in_it_is_packed_into_a_valid_bundle()
    {
        Files();
        var report = BundlePacker.Pack(_dir, Request());

        Assert.True(report.IsValid, string.Join("; ", report.Issues.Select(i => i.Code + ": " + i.Message)));
        Assert.True(File.Exists(Path.Combine(_dir, "build.json")));
        Assert.Equal(3, report.Manifest!.Files.Count);
        Assert.Equal("app/NOTICES.txt", report.Manifest.Notices);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public void Packing_the_same_folder_twice_gives_the_same_fingerprint_and_a_changed_file_gives_a_new_one()
    {
        Files();
        var first = BundlePacker.Pack(_dir, Request()).Fingerprint;
        Assert.Equal(first, BundlePacker.Pack(_dir, Request()).Fingerprint);

        File.WriteAllText(Path.Combine(_dir, "app", "index.html"), "<title>changed</title>");
        Assert.NotEqual(first, BundlePacker.Pack(_dir, Request()).Fingerprint);
    }

    [Fact]
    public void A_pack_request_that_breaks_the_rules_is_reported_not_written_as_valid()
    {
        Files();
        var report = BundlePacker.Pack(_dir, Request(license: "MIT; bad"));
        Assert.False(report.IsValid);
        Assert.Contains(report.Issues, i => i.Code == "license-invalid");

        Directory.Delete(Path.Combine(_dir, "app"), recursive: true);
        Assert.False(BundlePacker.Pack(_dir, Request()).IsValid);
    }

    [Fact]
    public void An_old_manifest_is_replaced_and_the_manifest_itself_is_never_listed()
    {
        Files();
        File.WriteAllText(Path.Combine(_dir, "build.json"), "{ stale }");
        var report = BundlePacker.Pack(_dir, Request());
        Assert.True(report.IsValid);
        Assert.DoesNotContain(report.Manifest!.Files, f => f.Path.Equals("build.json", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Files_outside_wasm_and_app_are_not_part_of_the_bundle()
    {
        Files();
        Directory.CreateDirectory(Path.Combine(_dir, "data"));
        File.WriteAllBytes(Path.Combine(_dir, "data", "save.bin"), [1, 2, 3]);
        var report = BundlePacker.Pack(_dir, Request());
        Assert.True(report.IsValid);
        Assert.DoesNotContain(report.Manifest!.Files, f => f.Path.StartsWith("data/"));
    }

    [Fact]
    public void A_file_over_the_chunk_threshold_is_listed_in_chunks_whose_hashes_match_and_a_small_one_is_not()
    {
        Files();
        var data = new byte[3 * 8192 + 100]; new Random(7).NextBytes(data); // 4 chunks of 8192, the last short
        Directory.CreateDirectory(Path.Combine(_dir, "app", "data"));
        File.WriteAllBytes(Path.Combine(_dir, "app", "data", "big.bin"), data);

        var report = BundlePacker.Pack(_dir, Request() with { ChunkOverBytes = 10_000, ChunkSize = 8192 });

        Assert.True(report.IsValid, string.Join("; ", report.Issues.Select(i => i.Code + ": " + i.Message)));
        var big = report.Manifest!.Files.Single(f => f.Path == "app/data/big.bin");
        Assert.Null(big.Sha256);
        Assert.Equal(8192, big.ChunkSize);
        Assert.Equal(4, big.Chunks!.Count);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data.AsSpan(3 * 8192))).ToLowerInvariant(), big.Chunks[3]);
        Assert.All(report.Manifest.Files.Where(f => f.Path != "app/data/big.bin"), f => Assert.NotNull(f.Sha256));

        data[9000] ^= 0xFF; // inside chunk 2
        File.WriteAllBytes(Path.Combine(_dir, "app", "data", "big.bin"), data);
        Assert.Contains(BundleValidator.Validate(_dir).Issues, i => i.Code == "chunk-mismatch" && i.Message.Contains("chunk 2"));
    }

    [Fact]
    public void The_manifest_is_written_compact_and_a_game_with_thousands_of_files_fits()
    {
        Files();
        Directory.CreateDirectory(Path.Combine(_dir, "app", "assets"));
        for (var i = 0; i < 6000; i++) File.WriteAllText(Path.Combine(_dir, "app", "assets", $"x{i:D5}.dat"), "n" + i);
        var report = BundlePacker.Pack(_dir, Request());
        Assert.True(report.IsValid, string.Join("; ", report.Issues.Take(3).Select(i => i.Code + ": " + i.Message)));
        var text = File.ReadAllText(Path.Combine(_dir, "build.json"));
        Assert.DoesNotContain(Environment.NewLine, text);
        Assert.True(new FileInfo(Path.Combine(_dir, "build.json")).Length < BundleManifest.MaxBytes);
        Assert.NotNull(BundleValidator.ManifestFingerprint(_dir));
    }

    [Fact]
    public void Checking_a_bundle_reports_how_many_bytes_are_read_and_ends_at_the_total_and_can_be_stopped()
    {
        Files();
        var data = new byte[5 * 8192 + 7]; new Random(3).NextBytes(data);
        Directory.CreateDirectory(Path.Combine(_dir, "app", "data"));
        File.WriteAllBytes(Path.Combine(_dir, "app", "data", "big.bin"), data);
        Assert.True(BundlePacker.Pack(_dir, Request() with { ChunkOverBytes = 10_000, ChunkSize = 8192 }).IsValid);

        long lastDone = 0, lastTotal = 0;
        var report = BundleValidator.Validate(_dir, (done, total) => { lastDone = Math.Max(lastDone, done); lastTotal = total; });
        Assert.True(report.IsValid);
        Assert.Equal(lastTotal, lastDone);
        Assert.Equal(data.Length + Wasm.Length + "<title>x</title>".Length + "Example: MIT".Length, lastTotal);

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => BundleValidator.Validate(_dir, null, stop.Token));
    }
}
