// SPDX-License-Identifier: BUSL-1.1
using System.Xml.Linq;
using Xunit;

namespace Helios.Tests.Unit;

/// <summary>The memory settings of the host (plan W15, step 5) are in its project file and stay there: the workstation collector with background collections, and a conserving heap.</summary>
public sealed class HostMemorySettingsTests
{
    private static XDocument Project()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Helios.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return XDocument.Load(Path.Combine(dir!.FullName, "src", "Helios.Host", "Helios.Host.csproj"));
    }

    [Fact]
    public void The_host_uses_the_workstation_collector_with_background_collections_and_a_conserving_heap()
    {
        var project = Project();
        string? Property(string name) => project.Descendants(name).SingleOrDefault()?.Value.Trim();

        Assert.Equal("false", Property("ServerGarbageCollection"));       // the web SDK's own default is true, which keeps a heap per core
        Assert.Equal("true", Property("ConcurrentGarbageCollection"));
        var conserve = project.Descendants("RuntimeHostConfigurationOption").Single(e => (string?)e.Attribute("Include") == "System.GC.ConserveMemory");
        Assert.Equal("7", (string?)conserve.Attribute("Value"));
    }
}
