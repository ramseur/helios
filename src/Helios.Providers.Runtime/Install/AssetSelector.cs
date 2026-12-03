// SPDX-License-Identifier: BUSL-1.1
using System.Text.RegularExpressions;

namespace Helios.Providers.Runtime.Install;

public static class AssetSelector
{
    /// <summary>
    /// Picks the release and file to install. Releases are ordered by publish date, never by parsing tags,
    /// because tags look like "v0.0.7-pulse" rather than version numbers. Pre-releases are skipped unless
    /// a specific version is requested.
    /// </summary>
    public static (ReleaseInfo Release, ReleaseAsset Asset)? Select(
        IEnumerable<ReleaseInfo> releases, string assetPattern, string platform, string? version = null)
    {
        var matcher = ToRegex(assetPattern, platform);

        var candidates = version is null
            ? releases.Where(r => !r.IsPrerelease)
            : releases.Where(r => string.Equals(r.Tag, version, StringComparison.Ordinal));

        foreach (var release in candidates.OrderByDescending(r => r.PublishedAt))
        {
            var asset = release.Assets
                .Where(a => matcher.IsMatch(a.Name))
                .OrderBy(a => a.Name, StringComparer.Ordinal)
                .FirstOrDefault();
            if (asset is not null) return (release, asset);
        }

        return null;
    }

    /// <summary>Turns "example-*-{platform}.*" into an anchored, case-insensitive regex.</summary>
    public static Regex ToRegex(string pattern, string platform)
    {
        var expanded = pattern.Replace("{platform}", platform, StringComparison.Ordinal);
        var escaped = Regex.Escape(expanded).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal);
        return new Regex("^" + escaped + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
