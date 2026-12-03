// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Providers;
using Xunit;

namespace Helios.Tests.Unit;

public sealed class LibraryPathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "helios-lib-" + Guid.NewGuid().ToString("N"));

    public LibraryPathsTests() => Directory.CreateDirectory(Path.Combine(_root, "games", "demo"));

    public void Dispose()
    {
        // Links first, on their own: deleting through a junction recursively is refused, and must never reach its target.
        foreach (var dir in Directory.Exists(_root) ? Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories).ToList() : [])
            if (new DirectoryInfo(dir).LinkTarget is not null) try { Directory.Delete(dir); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try { Directory.Delete(_root, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("games")]
    [InlineData("..\\games")]
    public void Root_must_be_absolute(string path) => Assert.Null(LibraryPaths.NormalizeRoot(path));

    [Fact]
    public void Root_is_normalized_and_trailing_separators_removed()
    {
        var n = LibraryPaths.NormalizeRoot(_root + Path.DirectorySeparatorChar + "games" + Path.DirectorySeparatorChar);
        Assert.Equal(Path.Combine(_root, "games"), n);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("a/../../x")]
    [InlineData("/etc/passwd")]
    [InlineData("\\\\server\\share")]
    [InlineData("C:\\Windows")]
    [InlineData("a/b:stream")]
    [InlineData("")]
    [InlineData(".")]
    public void Relative_paths_that_could_escape_are_rejected(string rel) => Assert.Null(LibraryPaths.NormalizeRelative(rel));

    [Fact]
    public void Relative_path_uses_platform_separators()
    {
        Assert.Equal("a" + Path.DirectorySeparatorChar + "b", LibraryPaths.NormalizeRelative("a/b"));
        Assert.Equal("a" + Path.DirectorySeparatorChar + "b", LibraryPaths.NormalizeRelative("a\\b"));
    }

    [Fact]
    public void Resolve_returns_a_path_inside_the_root()
    {
        var p = LibraryPaths.Resolve(Path.Combine(_root, "games"), "demo");
        Assert.Equal(Path.Combine(_root, "games", "demo"), p);
    }

    [Fact]
    public void Resolve_rejects_traversal()
    {
        Assert.Null(LibraryPaths.Resolve(Path.Combine(_root, "games"), "..\\games2"));
        Assert.Null(LibraryPaths.Resolve(Path.Combine(_root, "games"), "demo\\..\\..\\x"));
    }

    /// <summary>
    /// A link from <paramref name="link"/> to <paramref name="target"/>: a symbolic link where the account may make one, else (on Windows, where that needs a
    /// right most accounts lack) a directory junction, which any account can make and which the code must treat the same way.
    /// </summary>
    private static void LinkFolder(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); return; }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is UnauthorizedAccessException or IOException) { }
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        Assert.True(Directory.Exists(link), "could not make a directory junction");
    }

    [Fact]
    public void Resolve_rejects_a_link_that_leads_outside_the_root()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        LinkFolder(Path.Combine(_root, "games", "escape"), outside);
        Assert.Null(LibraryPaths.Resolve(Path.Combine(_root, "games"), "escape"));
    }

    [Fact]
    public void Resolve_allows_a_link_that_stays_inside_the_root()
    {
        LinkFolder(Path.Combine(_root, "games", "also-demo"), Path.Combine(_root, "games", "demo"));
        Assert.Equal(Path.Combine(_root, "games", "also-demo"), LibraryPaths.Resolve(Path.Combine(_root, "games"), "also-demo"));
    }

    [Fact]
    public void Resolve_follows_a_root_that_is_itself_a_link()
    {
        var real = Directory.CreateDirectory(Path.Combine(_root, "real-games", "demo")).Parent!.FullName;
        var root = Path.Combine(_root, "linked-games");
        LinkFolder(root, real);
        LinkFolder(Path.Combine(real, "also-demo"), Path.Combine(real, "demo"));          // a link inside it, pointing inside it
        Assert.NotNull(LibraryPaths.Resolve(root, "also-demo"));                              // judged against where the root really is
        LinkFolder(Path.Combine(real, "escape"), Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName);
        Assert.Null(LibraryPaths.Resolve(root, "escape"));
    }

    [Theory]
    [InlineData("Ember Drift", false, "Ember Drift")]
    [InlineData("ps5/Ember Drift.zar", true, "Ember Drift")]
    public void Default_name_comes_from_the_path(string rel, bool isFile, string expected) =>
        Assert.Equal(expected, LibraryPaths.DefaultName(rel, isFile));
}
