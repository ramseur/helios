// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Helios.Apps;

namespace Helios.Tests.Unit;

/// <summary>An app's own build folder: a build.json, wasm/ and app/ folders, every file listed with its hash. Anything off is refused.</summary>
public sealed class BundleValidatorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-bundle-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    /// <summary>A valid empty WebAssembly module with one type section: the 8-byte header, then section 1 of 4 bytes.</summary>
    private static readonly byte[] Wasm = [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00, 0x01, 0x04, 0x01, 0x60, 0x00, 0x00];

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class Spec
    {
        public Dictionary<string, byte[]> Files { get; } = new()
        {
            ["wasm/app32.wasm"] = Wasm,
            ["wasm/app64.wasm"] = [.. Wasm, 0x00, 0x01, 0x61], // plus an empty custom section named "a"... made valid below
            ["app/index.html"] = Encoding.UTF8.GetBytes("<!doctype html><title>x</title>"),
            ["app/main.js"] = Encoding.UTF8.GetBytes("console.log(1)"),
            ["app/NOTICES.txt"] = Encoding.UTF8.GetBytes("Test App: MIT. Full text follows."),
        };
        public List<object> Builds { get; } = [new { target = "wasm64", file = "wasm/app64.wasm", requires = new[] { "memory64" } }, new { target = "wasm32", file = "wasm/app32.wasm" }];
        public string Entry { get; set; } = "app/index.html";
        public string? Notices { get; set; } = "app/NOTICES.txt";
        public string[] Network { get; set; } = [];
        public object? Extra { get; set; }
        public Dictionary<string, object?> Override { get; } = new();
    }

    private Spec NewSpec()
    {
        var spec = new Spec();
        spec.Files["wasm/app64.wasm"] = [.. Wasm, 0x00, 0x02, 0x01, 0x61]; // custom section (id 0), size 2: name length 1, name "a"
        return spec;
    }

    /// <summary>Writes the files and a build.json that lists each one (wasm/ and app/ and anything else in Files) with its real size and hash.</summary>
    private string Write(Spec spec, Func<string, bool>? skipListing = null)
    {
        foreach (var (rel, bytes) in spec.Files)
        {
            var path = Path.Combine(_dir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        var listed = spec.Files.Where(f => skipListing?.Invoke(f.Key) != true)
            .Select(f => (object)new { path = f.Key, size = f.Value.LongLength, sha256 = Hex(f.Value) }).ToList();
        if (spec.Extra is not null) listed.Add(spec.Extra);

        var manifest = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["name"] = "Test App",
            ["version"] = "1.0",
            ["publisher"] = "Tester",
            ["license"] = new { id = "MIT", termsUrl = "https://example.org/terms", sourceUrl = "https://example.org/src" },
            ["runtime"] = "wasm",
            ["entry"] = spec.Entry,
            ["builds"] = spec.Builds,
            ["network"] = spec.Network,
            ["files"] = listed,
        };
        if (spec.Notices is not null) manifest["notices"] = spec.Notices;
        foreach (var (k, v) in spec.Override) { if (v is null) manifest.Remove(k); else manifest[k] = v; }
        File.WriteAllText(Path.Combine(_dir, "build.json"), JsonSerializer.Serialize(manifest));
        return _dir;
    }

    private BundleReport Check() => BundleValidator.Validate(_dir);
    private static bool Has(BundleReport r, string code) => r.Issues.Any(i => i.Code == code && i.IsError);

    [Fact]
    public void A_good_bundle_passes_and_gets_a_fingerprint()
    {
        Write(NewSpec());
        var report = Check();

        Assert.True(report.IsValid, string.Join("; ", report.Issues.Select(i => i.Code + ": " + i.Message)));
        Assert.Equal(64, report.Fingerprint!.Length);
        Assert.Equal(report.Fingerprint, Check().Fingerprint); // the same bundle, the same fingerprint
        Assert.Equal("Test App", report.Manifest!.Name);
        Assert.Equal(["wasm64", "wasm32"], report.Manifest.Builds.Select(b => b.Target));
    }

    [Fact]
    public void Changing_a_file_or_the_manifest_changes_the_fingerprint()
    {
        var spec = NewSpec();
        Write(spec);
        var before = Check().Fingerprint;

        spec.Files["app/main.js"] = Encoding.UTF8.GetBytes("console.log(2)");
        Write(spec);
        var afterFile = Check().Fingerprint;
        Assert.NotEqual(before, afterFile);

        spec.Network = ["example.org"];
        Write(spec);
        Assert.NotEqual(afterFile, Check().Fingerprint);
    }

    [Fact]
    public void A_missing_manifest_or_folder_is_refused()
    {
        Assert.True(Has(Check(), "manifest-missing"));
        Assert.True(Has(BundleValidator.Validate(Path.Combine(_dir, "nope")), "folder-missing"));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void A_manifest_that_is_not_the_right_shape_is_refused(string text)
    {
        File.WriteAllText(Path.Combine(_dir, "build.json"), text);
        Assert.True(Has(Check(), "manifest-invalid"));
    }

    [Fact]
    public void A_manifest_with_a_missing_field_a_new_schema_or_another_runtime_is_refused()
    {
        var spec = NewSpec();
        spec.Override["name"] = null;
        Write(spec);
        Assert.True(Has(Check(), "manifest-invalid"));

        spec = NewSpec(); spec.Override["schemaVersion"] = 2; Write(spec);
        Assert.True(Has(Check(), "schema-unsupported"));

        spec = NewSpec(); spec.Override["runtime"] = "native"; Write(spec);
        Assert.True(Has(Check(), "runtime-unsupported"));

        // An empty list of builds is a build with no WebAssembly file of its own (its engine loads from outside). The build can describe that; Helios adds such an app only when an admin
        // turns on "Build with no WebAssembly file" for it. A build.json with no "builds" list at all is still not a build.json.
        spec = NewSpec(); spec.Override["builds"] = new object[0]; Write(spec);
        Assert.False(Has(Check(), "no-builds"));
        Assert.True(Check().IsValid);
        spec = NewSpec(); spec.Override["builds"] = null; Write(spec);
        Assert.True(Has(Check(), "manifest-invalid"));
    }

    [Fact]
    public void A_file_whose_content_or_size_differs_from_its_listing_is_refused()
    {
        Write(NewSpec());
        File.WriteAllText(Path.Combine(_dir, "app", "main.js"), "console.log(666)"); // same idea, different bytes
        var changed = Check();
        Assert.True(Has(changed, "hash-mismatch") || Has(changed, "size-mismatch"));
        Assert.Null(changed.Fingerprint);

        Write(NewSpec());
        File.WriteAllText(Path.Combine(_dir, "app", "main.js"), "console.log(1) // the same length is not needed");
        Assert.True(Has(Check(), "size-mismatch"));

        Write(NewSpec());
        File.WriteAllBytes(Path.Combine(_dir, "app", "main.js"), Encoding.UTF8.GetBytes("console.log(7)")); // same length, other content
        Assert.True(Has(Check(), "hash-mismatch"));
    }

    [Fact]
    public void A_listed_file_that_is_missing_is_refused()
    {
        Write(NewSpec());
        File.Delete(Path.Combine(_dir, "app", "main.js"));
        Assert.True(Has(Check(), "file-missing"));
    }

    [Fact]
    public void A_file_in_wasm_or_app_that_the_manifest_does_not_list_is_refused_but_other_folders_are_the_apps_own_data()
    {
        var spec = NewSpec();
        spec.Files["app/sneaky.js"] = Encoding.UTF8.GetBytes("evil()");
        Write(spec, skipListing: f => f == "app/sneaky.js");
        Assert.True(Has(Check(), "file-unlisted"));

        spec = NewSpec();
        Directory.CreateDirectory(Path.Combine(_dir, "data"));
        File.WriteAllText(Path.Combine(_dir, "data", "save.bin"), "the app's own data");
        File.Delete(Path.Combine(_dir, "app", "sneaky.js"));
        Write(spec);
        Assert.True(Check().IsValid);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("wasm/../../outside.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("app/..\\..\\x")]
    public void A_listed_path_that_leaves_the_folder_is_refused(string path)
    {
        var spec = NewSpec();
        spec.Extra = new { path, size = 1L, sha256 = new string('a', 64) };
        Write(spec);
        Assert.True(Has(Check(), "path-unsafe"));
    }

    [Fact]
    public void A_link_that_leads_out_of_the_folder_is_refused()
    {
        var outside = Directory.CreateTempSubdirectory("helios-outside-").FullName;
        var link = Path.Combine(_dir, "app", "link");
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
            Write(NewSpec());
            if (!TryMakeDirectoryLink(link, outside)) Assert.Fail("This machine cannot make a directory link, so this test cannot run here.");
            Assert.Contains(Check().Issues, i => i.IsError && (i.Code == "path-unsafe" || i.Code == "file-unlisted"));
        }
        finally
        {
            try { Directory.Delete(link); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the link itself, never what it points at
            Directory.Delete(outside, recursive: true);
        }
    }

    /// <summary>A symbolic link, or on Windows without the privilege for one, a directory junction (which needs none).</summary>
    private static bool TryMakeDirectoryLink(string path, string target)
    {
        try { Directory.CreateSymbolicLink(path, target); return new DirectoryInfo(path).LinkTarget is not null; }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { }

        if (!OperatingSystem.IsWindows()) return false;
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{path}\" \"{target}\"")
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        process.WaitForExit();
        return Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is not null;
    }

    [Theory]
    [InlineData(new byte[] { 0x00, 0x61, 0x73, 0x6E, 0x01, 0x00, 0x00, 0x00 }, "wasm-invalid")]                       // wrong magic
    [InlineData(new byte[] { 0x00, 0x61, 0x73, 0x6D, 0x02, 0x00, 0x00, 0x00 }, "wasm-invalid")]                       // wrong version
    [InlineData(new byte[] { 0x00, 0x61, 0x73 }, "wasm-invalid")]                                                      // too short
    [InlineData(new byte[] { 0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00, 0x01, 0x7F, 0x00 }, "wasm-invalid")]    // a section that runs past the end
    [InlineData(new byte[] { 0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00, 0x63, 0x00 }, "wasm-invalid")]          // an unknown section id
    public void A_build_that_is_not_valid_webassembly_is_refused(byte[] bytes, string code)
    {
        var spec = NewSpec();
        spec.Files["wasm/app32.wasm"] = bytes;
        Write(spec);
        Assert.True(Has(Check(), code));
    }

    [Fact]
    public void A_header_only_module_is_valid()
    {
        var spec = NewSpec();
        spec.Files["wasm/app32.wasm"] = Wasm[..8];
        Write(spec);
        Assert.True(Check().IsValid);
    }

    [Fact]
    public void Builds_must_be_known_unique_and_listed()
    {
        var spec = NewSpec();
        spec.Builds.Add(new { target = "wasm32", file = "wasm/app32.wasm" });
        Write(spec);
        Assert.True(Has(Check(), "build-duplicate"));

        spec = NewSpec(); spec.Builds.Clear(); spec.Builds.Add(new { target = "wasm16", file = "wasm/app32.wasm" }); Write(spec);
        Assert.True(Has(Check(), "build-target-unknown"));

        spec = NewSpec(); spec.Builds.Add(new { target = "wasm32", file = "wasm/other.wasm" }); spec.Builds.RemoveAt(1); Write(spec);
        Assert.True(Has(Check(), "build-file-unlisted"));
    }

    [Fact]
    public void A_bundle_with_no_wasm32_build_still_passes_but_is_warned()
    {
        var spec = NewSpec();
        spec.Builds.RemoveAt(1);
        Write(spec);
        var report = Check();
        Assert.True(report.IsValid);
        Assert.Contains(report.Issues, i => i.Code == "wasm32-fallback-missing" && !i.IsError);
    }

    [Fact]
    public void The_entry_page_must_be_a_listed_file_under_app()
    {
        var spec = NewSpec(); spec.Entry = "app/missing.html"; Write(spec);
        Assert.True(Has(Check(), "entry-missing"));

        spec = NewSpec(); spec.Entry = "wasm/app32.wasm"; Write(spec);
        Assert.True(Has(Check(), "entry-missing"));
    }

    [Theory]
    [InlineData("https://evil.com")]
    [InlineData("a b")]
    [InlineData("")]
    [InlineData("evil.com/path")]
    public void A_network_entry_must_be_a_plain_host_name(string host)
    {
        var spec = NewSpec(); spec.Network = [host]; Write(spec);
        Assert.True(Has(Check(), "network-invalid"));
    }

    [Fact]
    public void Plain_host_names_with_a_port_are_accepted()
    {
        var spec = NewSpec(); spec.Network = ["example.org", "api.example.org:8443"]; Write(spec);
        Assert.True(Check().IsValid);
    }

    [Fact]
    public void A_listed_file_is_listed_once()
    {
        var spec = NewSpec();
        spec.Extra = new { path = "app/main.js", size = (long)spec.Files["app/main.js"].Length, sha256 = Hex(spec.Files["app/main.js"]) };
        Write(spec);
        Assert.True(Has(Check(), "file-duplicate"));
    }

    // ------------------------------------------------------------ large data in chunks

    private void WriteChunked(int chunkSize, byte[] data, Action<List<string>>? tamperList = null)
    {
        var spec = NewSpec();
        Write(spec);
        Directory.CreateDirectory(Path.Combine(_dir, "data"));
        File.WriteAllBytes(Path.Combine(_dir, "data", "big.bin"), data);
        var chunks = new List<string>();
        for (var i = 0; i < data.Length; i += chunkSize) chunks.Add(Hex(data[i..Math.Min(i + chunkSize, data.Length)]));
        tamperList?.Invoke(chunks);

        var manifest = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(Path.Combine(_dir, "build.json")))!;
        var files = JsonSerializer.Deserialize<List<JsonElement>>(manifest["files"].GetRawText())!;
        var all = new List<object>(files.Select(f => (object)f)) { new { path = "data/big.bin", size = (long)data.Length, chunkSize, chunks } };
        var rebuilt = manifest.ToDictionary(k => k.Key, k => (object)k.Value);
        rebuilt["files"] = all;
        File.WriteAllText(Path.Combine(_dir, "build.json"), JsonSerializer.Serialize(rebuilt));
    }

    [Fact]
    public void A_large_file_listed_in_chunks_is_checked_chunk_by_chunk()
    {
        var data = new byte[10_000];
        new Random(1).NextBytes(data);
        WriteChunked(4096, data);
        Assert.True(Check().IsValid, string.Join("; ", Check().Issues.Select(i => i.Code + ": " + i.Message)));
    }

    [Fact]
    public void A_changed_chunk_is_named_and_refused()
    {
        var data = new byte[10_000];
        new Random(1).NextBytes(data);
        WriteChunked(4096, data);
        var path = Path.Combine(_dir, "data", "big.bin");
        var bytes = File.ReadAllBytes(path);
        bytes[5000] ^= 0xFF; // inside the second chunk (4096..8191)
        File.WriteAllBytes(path, bytes);

        var issue = Check().Issues.Single(i => i.Code == "chunk-mismatch");
        Assert.Contains("chunk 2", issue.Message);
    }

    [Fact]
    public void A_chunk_list_of_the_wrong_length_is_refused()
    {
        var data = new byte[10_000];
        new Random(1).NextBytes(data);
        WriteChunked(4096, data, list => list.RemoveAt(list.Count - 1));
        Assert.True(Has(Check(), "chunks-invalid"));
    }

    // ------------------------------------------------------------ the license notice standard

    [Fact]
    public void A_bundle_that_follows_the_license_notice_standard_has_nothing_to_warn_about()
    {
        Write(NewSpec());
        var report = Check();
        Assert.True(report.IsValid);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public void A_bundle_with_no_notices_file_and_no_links_is_valid_but_warned_about_each()
    {
        var spec = NewSpec();
        spec.Notices = null;
        spec.Override["license"] = new { id = "MIT" };
        Write(spec);

        var report = Check();
        Assert.True(report.IsValid);
        Assert.Contains(report.Issues, i => i.Code == "notices-not-provided" && !i.IsError);
        Assert.Contains(report.Issues, i => i.Code == "terms-link-missing" && !i.IsError);
        Assert.Contains(report.Issues, i => i.Code == "source-link-missing" && !i.IsError);
    }

    [Fact]
    public void A_proprietary_app_with_a_custom_license_is_not_warned_about_a_missing_source_terms_or_notices()
    {
        var spec = NewSpec();
        spec.Notices = null;
        spec.Override["license"] = new { id = "LicenseRef-Proprietary" };
        Write(spec);

        var report = Check();
        Assert.True(report.IsValid);
        Assert.Empty(report.Issues);   // no public source to link, nothing to nag about
    }

    [Fact]
    public void A_link_a_proprietary_app_does_give_must_still_be_https()
    {
        var spec = NewSpec();
        spec.Notices = null;
        spec.Override["license"] = new { id = "LicenseRef-Proprietary", termsUrl = "http://example.com/eula" };
        Write(spec);

        var report = Check();
        Assert.False(report.IsValid);
        Assert.Contains(report.Issues, i => i.Code == "link-invalid" && i.IsError);
    }

    [Fact]
    public void A_notices_file_the_manifest_does_not_list_is_refused()
    {
        var spec = NewSpec();
        spec.Notices = "app/OTHER-NOTICES.txt";
        Write(spec);
        Assert.True(Has(Check(), "notices-missing"));
    }

    [Theory]
    [InlineData("MIT")]
    [InlineData("CC0-1.0 AND MIT")]
    [InlineData("Apache-2.0 WITH LLVM-exception")]
    [InlineData("GPL-2.0-or-later")]
    [InlineData("(MIT OR Apache-2.0)")]
    public void A_license_id_written_as_an_spdx_expression_is_accepted(string id)
    {
        var spec = NewSpec();
        spec.Override["license"] = new { id, termsUrl = "https://example.org/t", sourceUrl = "https://example.org/s" };
        Write(spec);
        Assert.True(Check().IsValid);
    }

    [Theory]
    [InlineData("MIT; rm -rf /")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("MIT\nGPL")]
    public void A_license_id_with_other_characters_is_refused(string id)
    {
        var spec = NewSpec();
        spec.Override["license"] = new { id, termsUrl = "https://example.org/t", sourceUrl = "https://example.org/s" };
        Write(spec);
        Assert.True(Has(Check(), "license-invalid"));
    }

    [Theory]
    [InlineData("http://example.org/terms")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://example.org/x")]
    [InlineData("not a url")]
    public void The_license_and_source_links_must_be_https_addresses(string link)
    {
        var spec = NewSpec();
        spec.Override["license"] = new { id = "MIT", termsUrl = link, sourceUrl = "https://example.org/s" };
        Write(spec);
        Assert.True(Has(Check(), "link-invalid"));

        spec = NewSpec();
        spec.Override["license"] = new { id = "MIT", termsUrl = "https://example.org/t", sourceUrl = link };
        Write(spec);
        Assert.True(Has(Check(), "link-invalid"));
    }
}
