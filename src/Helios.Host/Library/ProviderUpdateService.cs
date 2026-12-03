// SPDX-License-Identifier: BUSL-1.1
using System.Collections.Concurrent;
using Helios.Domain;
using Helios.Providers.Runtime;
using Helios.Providers.Runtime.Install;

namespace Helios.Host.Library;

/// <summary>What the last "Check for updates" found for one provider.</summary>
public sealed record UpdateNotice(string? Latest, bool UpdateAvailable, DateTimeOffset CheckedAt, string? Error);

/// <summary>The last results, kept in memory only. Nothing is checked until an admin presses the button.</summary>
public sealed class UpdateNotices
{
    private readonly ConcurrentDictionary<string, UpdateNotice> _all = new();
    public UpdateNotice? Get(string providerId) => _all.TryGetValue(providerId, out var n) ? n : null;
    public void Set(string providerId, UpdateNotice notice) => _all[providerId] = notice;
}

/// <summary>
/// Looks up the newest release of each provider on its official release page and compares it with what is installed.
/// It only tells the admin; it never downloads or installs anything. This is the only place Helios contacts a release page on its own,
/// and only when an admin asks.
/// </summary>
public sealed class ProviderUpdateService(IReleaseSource releases, IInstallRecordStore installs, UpdateNotices notices, TimeProvider clock)
{
    public async Task CheckAsync(IEnumerable<LoadedProvider> providers, string platform, CancellationToken ct)
    {
        foreach (var provider in providers.Where(p => p.IsCompatible))
        {
            var manifest = provider.Manifest;
            var now = clock.GetUtcNow();
            try
            {
                if (manifest.Source.Type != "github-release" || !GitHubReleaseSource.IsValidRepo(manifest.Source.Repo))
                {
                    notices.Set(manifest.Id, new(null, false, now, "This provider's release source can't be checked."));
                    continue;
                }

                var all = await releases.ListReleasesAsync(manifest.Source.Repo, ct);
                var latest = AssetSelector.Select(all, manifest.Source.AssetPattern, platform, null)?.Release.Tag;
                var have = (await installs.ListAsync(manifest.Id, ct)).Select(r => r.Version).ToHashSet();
                notices.Set(manifest.Id, latest is null
                    ? new(null, false, now, "No release has a download for this platform.")
                    : new(latest, !have.Contains(latest), now, null));
            }
            catch (HttpRequestException)
            {
                notices.Set(manifest.Id, new(null, false, now, "Couldn't reach the release page."));
            }
        }
    }
}
