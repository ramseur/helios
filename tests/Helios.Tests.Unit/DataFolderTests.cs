// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;

namespace Helios.Tests.Unit;

/// <summary>An app's data folder (plan W16 step 2): what is listed, what is left out, and what changes the fingerprint.</summary>
public sealed class DataFolderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-data-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void Every_servable_file_is_listed_with_its_size_and_dot_files_hidden_files_and_odd_names_are_left_out()
    {
        Write("base/pak0.pak", "12345");
        Write("readme.txt", "hi");
        Write(".secret", "no");
        Write("base/.cache/x.bin", "no");
        File.SetAttributes(Write("hidden.cfg", "no"), FileAttributes.Hidden);

        var scan = DataFolder.Scan(_dir);
        Assert.True(scan.IsValid, scan.Describe());
        Assert.Equal(["base/pak0.pak", "readme.txt"], scan.Files.Keys.Order());
        Assert.Equal(7, scan.Bytes);
        Assert.Equal(5, scan.Files["base/pak0.pak"]);
    }

    [Fact]
    public void The_fingerprint_changes_when_a_file_is_changed_added_removed_or_renamed_and_not_otherwise()
    {
        Write("a.bin", "aaaa");
        Write("b.bin", "bbbb");
        var first = DataFolder.Scan(_dir).Fingerprint;
        Assert.Equal(first, DataFolder.Scan(_dir).Fingerprint);

        File.WriteAllText(Path.Combine(_dir, "a.bin"), "aaab");                 // same size, one byte different
        var changed = DataFolder.Scan(_dir).Fingerprint;
        Assert.NotEqual(first, changed);

        File.WriteAllText(Path.Combine(_dir, "a.bin"), "aaaa");
        Assert.Equal(first, DataFolder.Scan(_dir).Fingerprint);                 // put back, and it is the approved folder again

        Write("c.bin", "c");
        var added = DataFolder.Scan(_dir).Fingerprint;
        Assert.NotEqual(first, added);
        File.Delete(Path.Combine(_dir, "c.bin"));
        File.Move(Path.Combine(_dir, "b.bin"), Path.Combine(_dir, "d.bin"));
        Assert.NotEqual(first, DataFolder.Scan(_dir).Fingerprint);
    }

    [Fact]
    public void The_signature_changes_with_a_write_and_ignores_what_is_never_served()
    {
        Write("a.bin", "aaaa");
        var before = DataFolder.Signature(_dir);
        Assert.Equal(before, DataFolder.Signature(_dir));
        Write(".ignored", "x");
        Assert.Equal(before, DataFolder.Signature(_dir));
        Write("new.bin", "x");
        Assert.NotEqual(before, DataFolder.Signature(_dir));
    }

    [Fact]
    public void An_empty_or_missing_folder_is_not_valid()
    {
        Assert.False(DataFolder.Scan(_dir).IsValid);
        Write(".only-hidden", "x");
        Assert.Contains(DataFolder.Scan(_dir).Issues, i => i.Code == "data-empty");
        Assert.Contains(DataFolder.Scan(Path.Combine(_dir, "nope")).Issues, i => i.Code == "data-folder-missing");
    }

    [Fact]
    public void The_combined_fingerprint_depends_on_both_parts_and_on_which_is_which()
    {
        var a = DataFolder.Combine("build1", "data1");
        Assert.NotEqual(a, DataFolder.Combine("build2", "data1"));
        Assert.NotEqual(a, DataFolder.Combine("build1", "data2"));
        Assert.NotEqual(a, DataFolder.Combine("data1", "build1"));
        Assert.Equal(64, a.Length);
    }

    [Fact]
    public void Overlap_covers_the_same_folder_and_either_one_inside_the_other_but_not_neighbours()
    {
        var app = Path.Combine(_dir, "app");
        Assert.True(DataFolder.Overlaps(app, app));
        Assert.True(DataFolder.Overlaps(app, Path.Combine(app, "inner")));
        Assert.True(DataFolder.Overlaps(Path.Combine(app, "inner"), app));
        Assert.False(DataFolder.Overlaps(app, Path.Combine(_dir, "app2")));
        Assert.False(DataFolder.Overlaps(app, Path.Combine(_dir, "data")));
    }
}
