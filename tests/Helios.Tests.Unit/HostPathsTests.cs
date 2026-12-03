// SPDX-License-Identifier: BUSL-1.1
using Helios.Host;

namespace Helios.Tests.Unit;

public sealed class HostPathsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("helios-paths-").FullName;

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch (IOException) { } }

    private string MakeCheckout()
    {
        var checkout = Path.Combine(_root, "repo");
        var deep = Path.Combine(checkout, "src", "Helios.Host", "bin", "Debug", "net10.0");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(checkout, "Helios.slnx"), "<Solution />");
        return deep;
    }

    [Fact]
    public void Finds_the_checkout_from_deep_inside_the_build_output()
    {
        var deep = MakeCheckout();

        Assert.Equal(Path.Combine(_root, "repo"), HostPaths.FindSourceRoot(deep));
    }

    [Fact]
    public void Finds_nothing_outside_a_checkout()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "somewhere", "app")).FullName;

        Assert.Null(HostPaths.FindSourceRoot(elsewhere));
    }

    [Fact]
    public void Development_inside_a_checkout_uses_the_repository_root()
    {
        var deep = MakeCheckout();

        Assert.Equal(Path.Combine(_root, "repo"), HostPaths.HomeFolder(development: true, deep, currentDirectory: @"C:\anywhere"));
    }

    [Fact]
    public void Production_always_uses_the_folder_it_was_launched_from_even_inside_a_checkout()
    {
        var deep = MakeCheckout(); // for example a publish folder placed inside the repository

        Assert.Equal(@"C:\anywhere", HostPaths.HomeFolder(development: false, deep, currentDirectory: @"C:\anywhere"));
    }

    [Fact]
    public void Development_outside_a_checkout_uses_the_launch_folder()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "plain")).FullName;

        Assert.Equal(@"C:\anywhere", HostPaths.HomeFolder(development: true, elsewhere, currentDirectory: @"C:\anywhere"));
    }

    [Fact]
    public void Relative_settings_start_at_home_and_absolute_ones_are_left_alone()
    {
        var home = Path.Combine(_root, "home");
        var absolute = Path.Combine(_root, "elsewhere", "helios.db");

        Assert.Equal(Path.Combine(home, "data", "helios.db"), HostPaths.Resolve(null, Path.Combine("data", "helios.db"), home));
        Assert.Equal(Path.Combine(home, "providers"), HostPaths.Resolve("providers", "unused", home));
        Assert.Equal(Path.Combine(home, "providers"), HostPaths.Resolve("  ", "providers", home));
        Assert.Equal(absolute, HostPaths.Resolve(absolute, "unused", home));
    }
}
