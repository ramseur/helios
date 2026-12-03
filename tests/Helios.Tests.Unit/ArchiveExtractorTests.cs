// SPDX-License-Identifier: BUSL-1.1
using System.IO.Compression;
using Helios.Providers.Runtime.Install;

namespace Helios.Tests.Unit;

/// <summary>Unpacking a downloaded archive: only plain files, only inside the folder, and never a name that means something else on Windows.</summary>
public sealed class ArchiveExtractorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-zip-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Zip(params string[] names)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            foreach (var name in names)
                using (var writer = new StreamWriter(zip.CreateEntry(name).Open())) writer.Write("x");
        return path;
    }

    [Fact]
    public void Plain_files_in_folders_are_unpacked_including_names_that_start_with_dot_slash()
    {
        var target = Path.Combine(_dir, "out1");
        ArchiveExtractor.Extract(Zip("a.txt", "dir/b.txt", "./c.txt", "dir/sub.dir/d.cfg"), target);
        Assert.True(File.Exists(Path.Combine(target, "a.txt")));
        Assert.True(File.Exists(Path.Combine(target, "dir", "b.txt")));
        Assert.True(File.Exists(Path.Combine(target, "c.txt")));
        Assert.True(File.Exists(Path.Combine(target, "dir", "sub.dir", "d.cfg")));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("dir/../../escape.txt")]
    [InlineData("a.txt:hidden")]                 // writes a hidden stream of a.txt on Windows
    [InlineData("C:evil.txt")]
    [InlineData("dir/CON")]                      // device names
    [InlineData("nul.txt")]
    [InlineData("LPT1")]
    [InlineData("dir/name.")]                    // a trailing dot or space is dropped by Windows, so it is not the name it claims
    [InlineData("dir/name ")]
    public void A_name_that_escapes_or_means_something_else_is_refused_and_nothing_is_left_behind(string name)
    {
        var target = Path.Combine(_dir, "out2");
        var thrown = Assert.Throws<InstallException>(() => ArchiveExtractor.Extract(Zip("ok.txt", name), target));
        Assert.Equal(InstallFailure.ArchiveRejected, thrown.Failure);
        Assert.False(File.Exists(Path.Combine(_dir, "escape.txt")));
    }
}
