// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Library;

namespace Helios.Tests.Integration;

public sealed class BuildCacheTests
{
    [Fact]
    public void A_build_counts_as_verified_only_for_the_same_fingerprint_and_the_same_folder_signature()
    {
        var cache = new BuildCache();
        Assert.False(cache.IsVerified(@"C:\apps\one", "f1", "s1"));            // never checked

        cache.MarkVerified(@"C:\apps\one", "f1", "s1");
        Assert.True(cache.IsVerified(@"C:\apps\one", "f1", "s1"));
        Assert.True(cache.IsVerified(@"C:\APPS\ONE", "f1", "s1"));             // paths compare the way the file system does
        Assert.False(cache.IsVerified(@"C:\apps\one", "f2", "s1"));            // a different approved build
        Assert.False(cache.IsVerified(@"C:\apps\one", "f1", "s2"));            // something in the folder was written since
        Assert.False(cache.IsVerified(@"C:\apps\one", "f1", null));            // the folder can't be read: always check in full
        Assert.False(cache.IsVerified(@"C:\apps\one", null, "s1"));            // no approved fingerprint
        Assert.False(cache.IsVerified(@"C:\apps\two", "f1", "s1"));            // another app

        cache.Forget(@"C:\apps\one");
        Assert.False(cache.IsVerified(@"C:\apps\one", "f1", "s1"));
    }

    [Fact]
    public void The_manifest_is_parsed_once_until_the_file_changes()
    {
        var folder = Directory.CreateTempSubdirectory("helios-bc-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "app"));
            File.WriteAllBytes(Path.Combine(folder, "app", "module.wasm"), [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0]);
            File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<title>x</title>");
            Assert.True(Helios.Apps.BundlePacker.Pack(folder, new("T", "1", "P", "MIT", "https://example.org/t", "https://example.org/s", "app/index.html", [new("wasm32", "app/module.wasm")], [], null)).IsValid);

            var cache = new BuildCache();
            var first = cache.Manifest(folder);
            Assert.NotNull(first);
            Assert.Same(first, cache.Manifest(folder));                          // not parsed again
            Assert.Contains("app/index.html", first.Listed.Keys);

            var manifest = Path.Combine(folder, "build.json");
            File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"1\"", "\"2\""));
            File.SetLastWriteTimeUtc(manifest, DateTime.UtcNow.AddMinutes(1));
            var second = cache.Manifest(folder);
            Assert.NotSame(first, second);                                       // a changed manifest is read again
            Assert.Equal("2", second!.Manifest.Version);

            File.WriteAllText(manifest, "not json");
            File.SetLastWriteTimeUtc(manifest, DateTime.UtcNow.AddMinutes(2));
            Assert.Null(cache.Manifest(folder));                                 // and an invalid one gives nothing
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
