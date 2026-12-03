// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Host.Library;

/// <summary>
/// What an app's build says about how much it can leave on a person's device so it starts faster next time (see <see cref="FrameProbe.KeepScript"/> and
/// <c>helios-cache.js</c>). An estimate from the manifest, not a measurement: the program file (the largest listed <c>.wasm</c>, since an app loads one build) plus,
/// when the bundle carries <c>helios-cache.js</c>, every big file that is listed in chunks (the files that helper reads in blocks and keeps).
/// </summary>
public static class KeptEstimate
{
    /// <summary>From this much, a person is told before they open the app (<c>Helios:KeepWarningMegabytes</c> changes it).</summary>
    public const long WarnBytes = 1L << 30;

    /// <summary>The most the app can keep on a device, or null for an app with no build of its own (nothing is kept for it).</summary>
    public static long? MostKept(ParsedBuild? build)
    {
        if (build is null) return null;
        var files = build.Manifest.Files;
        var program = files.Where(f => f.Path.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase)).Select(f => f.Size).DefaultIfEmpty(0).Max();
        var helper = files.Any(f => f.Path.EndsWith("helios-cache.js", StringComparison.OrdinalIgnoreCase));
        var data = helper ? files.Where(f => f.Chunks is not null).Sum(f => f.Size) : 0;
        return program + data;
    }

    /// <summary>Every listed file added up: the size of the app on disk.</summary>
    public static long? AppSize(ParsedBuild? build) => build?.Manifest.Files.Sum(f => f.Size);

    /// <summary>"3.2 GB" or "480 MB"; under a megabyte it says "under 1 MB".</summary>
    public static string Text(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0} MB" : "under 1 MB";
}

/// <summary>The size from which a person is told, on the Library, how much an app can keep on their device.</summary>
public sealed record KeepWarning(long Bytes);
