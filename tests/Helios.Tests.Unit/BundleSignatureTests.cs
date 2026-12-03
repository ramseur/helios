// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;

namespace Helios.Tests.Unit;

/// <summary>The cheap folder signature that lets a build skip re-reading every file: it must change whenever anything in the build could have.</summary>
public sealed class BundleSignatureTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-sig-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Bundle()
    {
        var folder = Path.Combine(_dir, "app1");
        Directory.CreateDirectory(Path.Combine(folder, "app", "data"));
        File.WriteAllBytes(Path.Combine(folder, "app", "module.wasm"), [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0]);
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<title>x</title>");
        File.WriteAllText(Path.Combine(folder, "app", "data", "a.bin"), "aaaa");
        Assert.True(BundlePacker.Pack(folder, new PackRequest("T", "1", "P", "MIT", "https://example.org/t", "https://example.org/s", "app/index.html", [new PackBuild("wasm32", "app/module.wasm")], [], null)).IsValid);
        return folder;
    }

    [Fact]
    public void The_same_folder_gives_the_same_signature_and_no_file_content_is_needed_to_compute_it()
    {
        var folder = Bundle();
        Assert.Equal(BundleSignature.Compute(folder), BundleSignature.Compute(folder));
        Assert.Equal(64, BundleSignature.Compute(folder)!.Length);
    }

    [Fact]
    public void Writing_a_file_adding_one_removing_one_or_changing_the_manifest_all_change_it()
    {
        var folder = Bundle();
        var original = BundleSignature.Compute(folder);
        var data = Path.Combine(folder, "app", "data", "a.bin");

        File.SetLastWriteTimeUtc(data, File.GetLastWriteTimeUtc(data).AddSeconds(5));            // rewritten (same size, newer time)
        var rewritten = BundleSignature.Compute(folder);
        Assert.NotEqual(original, rewritten);

        File.WriteAllText(Path.Combine(folder, "app", "data", "b.bin"), "bb");                   // a file nobody listed
        var added = BundleSignature.Compute(folder);
        Assert.NotEqual(rewritten, added);

        File.Delete(Path.Combine(folder, "app", "data", "b.bin"));                               // gone again, but the folder was touched
        File.Delete(data);
        Assert.NotEqual(added, BundleSignature.Compute(folder));

        var folder2 = Bundle2();
        var before = BundleSignature.Compute(folder2);
        var manifest = Path.Combine(folder2, BundleValidator.ManifestFile);
        File.SetLastWriteTimeUtc(manifest, File.GetLastWriteTimeUtc(manifest).AddSeconds(5));    // the manifest itself
        Assert.NotEqual(before, BundleSignature.Compute(folder2));
    }

    private string Bundle2()
    {
        var folder = Path.Combine(_dir, "app2");
        Directory.CreateDirectory(Path.Combine(folder, "app"));
        File.WriteAllBytes(Path.Combine(folder, "app", "module.wasm"), [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0]);
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<title>y</title>");
        Assert.True(BundlePacker.Pack(folder, new PackRequest("T", "1", "P", "MIT", "https://example.org/t", "https://example.org/s", "app/index.html", [new PackBuild("wasm32", "app/module.wasm")], [], null)).IsValid);
        return folder;
    }

    [Fact]
    public void A_folder_with_no_manifest_or_that_does_not_exist_has_no_signature_so_it_is_always_checked_in_full()
    {
        Assert.Null(BundleSignature.Compute(Path.Combine(_dir, "nothing")));
        Directory.CreateDirectory(Path.Combine(_dir, "empty"));
        Assert.Null(BundleSignature.Compute(Path.Combine(_dir, "empty")));
    }
}
