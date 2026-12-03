// SPDX-License-Identifier: BUSL-1.1
using Helios.Providers;

namespace Helios.Host.Library;

/// <summary>Whether the disk that would hold a framework has room for it, and where it would go.</summary>
/// <param name="FreeBytes">Free space on that disk, or null if it can't be read.</param>
public sealed record SpaceCheck(string InstallPath, long NeededBytes, long? FreeBytes, bool PathTooLong)
{
    public bool? Enough => FreeBytes is null ? null : FreeBytes >= NeededBytes;
}

public static class FrameworkSpace
{
    /// <summary>The installer failed on Windows under a long folder path (doc/bundles.md section 7), so a long one is warned about.</summary>
    public const int LongPath = 60;

    /// <summary>
    /// The installed size, plus the archives kept while installing (measured: 0.74 GB for 2.07 GB), plus 1 GB for the libraries Emscripten
    /// builds into its own cache the first time a program is compiled (the first wasm64 build generated several; see doc/bundles.md section 7).
    /// </summary>
    public static long Needed(FrameworkInfo framework, string platform)
    {
        var archives = framework.Install?.Archives.GetValueOrDefault(platform)?.Sum(f => f.Size) ?? 0;
        return framework.ApproxSizeBytes + archives + (framework.Install?.Emsdk.Size ?? 0) + (1L << 30);
    }

    public static SpaceCheck Check(FrameworkInfo framework, string providerId, string installRoot, string platform)
    {
        var path = Path.GetFullPath(Path.Combine(installRoot, providerId, framework.Version));
        long? free = null;
        try
        {
            var probe = path;
            while (!Directory.Exists(probe) && Path.GetDirectoryName(probe) is { } up) probe = up;
            free = new DriveInfo(Path.GetPathRoot(probe)!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        return new SpaceCheck(path, Needed(framework, platform), free, path.Length > LongPath);
    }

    public static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";
}
