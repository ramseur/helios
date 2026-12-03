// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Microsoft.EntityFrameworkCore;

namespace Helios.Data;

public sealed class EfInstallRecordStore(HeliosDbContext db) : IInstallRecordStore
{
    public async Task<InstalledProviderVersion?> FindAsync(string providerId, string version, string assetName, CancellationToken ct) =>
        await db.InstalledProviders.AsNoTracking().SingleOrDefaultAsync(
            r => r.ProviderId == providerId && r.Version == version && r.AssetName == assetName, ct);

    // SQLite can't sort DateTimeOffset columns, so these lists are ordered after loading. There are only a handful of rows.
    public async Task<IReadOnlyList<InstalledProviderVersion>> ListAsync(string providerId, CancellationToken ct) =>
        (await db.InstalledProviders.AsNoTracking().Where(r => r.ProviderId == providerId).ToListAsync(ct))
            .OrderByDescending(r => r.InstalledAt).ToList();

    public async Task<IReadOnlyList<InstalledProviderVersion>> ListAllAsync(CancellationToken ct) =>
        (await db.InstalledProviders.AsNoTracking().ToListAsync(ct))
            .OrderBy(r => r.ProviderId, StringComparer.Ordinal).ThenByDescending(r => r.InstalledAt).ToList();

    public async Task AddCurrentAsync(InstalledProviderVersion record, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.InstalledProviders.Where(r => r.ProviderId == record.ProviderId && r.IsCurrent)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsCurrent, false), ct);
        record.IsCurrent = true;
        db.InstalledProviders.Add(record);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<bool> SetCurrentAsync(string providerId, string version, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.InstalledProviders.AnyAsync(r => r.ProviderId == providerId && r.Version == version, ct)) return false;

        await db.InstalledProviders.Where(r => r.ProviderId == providerId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsCurrent, r => r.Version == version), ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> SetPinnedAsync(string providerId, string version, bool pinned, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.InstalledProviders.AnyAsync(r => r.ProviderId == providerId && r.Version == version, ct)) return false;

        await db.InstalledProviders.Where(r => r.ProviderId == providerId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsPinned, r => pinned && r.Version == version), ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> RemoveAsync(string providerId, string version, CancellationToken ct) =>
        await db.InstalledProviders.Where(r => r.ProviderId == providerId && r.Version == version).ExecuteDeleteAsync(ct) > 0;
}
