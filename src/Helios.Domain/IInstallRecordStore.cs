// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Domain;

public interface IInstallRecordStore
{
    Task<InstalledProviderVersion?> FindAsync(string providerId, string version, string assetName, CancellationToken ct);
    Task<IReadOnlyList<InstalledProviderVersion>> ListAsync(string providerId, CancellationToken ct);
    Task<IReadOnlyList<InstalledProviderVersion>> ListAllAsync(CancellationToken ct);

    /// <summary>Adds a record and makes it the provider's current version.</summary>
    Task AddCurrentAsync(InstalledProviderVersion record, CancellationToken ct);

    /// <summary>Makes an already installed version current. Returns false if that version isn't installed.</summary>
    Task<bool> SetCurrentAsync(string providerId, string version, CancellationToken ct);

    /// <summary>Pins or unpins a version (pinning clears any other pin for that provider). Returns false if it isn't installed.</summary>
    Task<bool> SetPinnedAsync(string providerId, string version, bool pinned, CancellationToken ct);

    /// <summary>Forgets an installed version. Returns false if it isn't installed.</summary>
    Task<bool> RemoveAsync(string providerId, string version, CancellationToken ct);
}
