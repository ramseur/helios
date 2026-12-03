// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Providers.Runtime;

namespace Helios.Host;

/// <summary>A configured provider with its installed versions, as shown on the Providers pages.</summary>
public sealed record ProviderRow(LoadedProvider Provider, IReadOnlyList<InstalledProviderVersion> Installed);

/// <summary>What the shared provider card needs: the row, and whether it shows admin controls.</summary>
public sealed record ProviderCardModel(ProviderRow Row, bool Manage, Helios.Host.Library.UpdateNotice? Update = null,
    Helios.Host.Library.SpaceCheck? Space = null, bool Offered = true);

public static class ProviderListing
{
    public static async Task<IReadOnlyList<ProviderRow>> LoadAsync(
        IReadOnlyList<LoadedProvider> providers, IInstallRecordStore installs, CancellationToken ct)
    {
        var installed = (await installs.ListAllAsync(ct)).ToLookup(r => r.ProviderId);
        return providers.Select(p => new ProviderRow(p, installed[p.Manifest.Id].ToList())).ToList();
    }
}
