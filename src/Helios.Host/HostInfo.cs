// SPDX-License-Identifier: BUSL-1.1
using System.Reflection;

namespace Helios.Host;

/// <summary>Read-only facts about this installation, shown to admins on the overview page.</summary>
public sealed record HostInfo(string DataFolder, string Version)
{
    public static HostInfo Create(string dataFolder)
    {
        var informational = typeof(HostInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = informational?.Split('+')[0] ?? "unknown";
        return new HostInfo(dataFolder, version);
    }
}
