// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Host.Library;

public enum CatalogStatus { Available, Added, Blocked }

/// <summary>One line of the Catalog tab: the catalog's item, whether it is already in the library or cannot be added, and whether a download of it is under way or waiting for approval.</summary>
public sealed record CatalogEntry(CatalogItem Item, CatalogStatus Status, string? Reason, bool InProgress);

/// <summary>The Catalog tab's list: what ships in <c>catalog.json</c>, with a status on each entry.</summary>
public sealed class CatalogService(CatalogFile file, CatalogDownloads downloads, SampleApps samples, LibraryService library)
{
    /// <summary>An entry of the catalog is listed unless it is a local one whose copy is not on this host.</summary>
    private IEnumerable<CatalogItem> Listed => file.Items.Where(i => !i.IsLocal || (i.Helios.Local == CatalogService.HeliosCheckId && samples.HeliosCheck() is not null));

    public const string HeliosCheckId = "helios-check";

    /// <summary>How many entries the tab lists (the count on the tab).</summary>
    public int Count => Listed.Count();

    public CatalogItem? Find(string? id) => Listed.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));

    public async Task<IReadOnlyList<CatalogEntry>> ListAsync(CancellationToken ct)
    {
        var folders = (await library.ListItemsAsync(ct)).Select(a => Normal(a.Item.AppFolder)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var job = downloads.Current;
        var entries = new List<CatalogEntry>();
        foreach (var item in Listed)
        {
            var folder = item.IsLocal ? samples.HeliosCheck()?.Folder : downloads.FolderOf(item.Id);
            if (folder is not null && folders.Contains(Normal(folder))) { entries.Add(new(item, CatalogStatus.Added, null, false)); continue; }

            var inProgress = job is not null && string.Equals(job.ItemId, item.Id, StringComparison.OrdinalIgnoreCase) && job.Phase is CatalogPhase.Downloading or CatalogPhase.Checked;
            var reason = item.IsLocal ? null : downloads.Blocker(item);
            entries.Add(new(item, reason is null || inProgress ? CatalogStatus.Available : CatalogStatus.Blocked, inProgress ? null : reason, inProgress));
        }

        return entries;
    }

    private static string Normal(string? path) => (path ?? "").TrimEnd(Path.DirectorySeparatorChar);
}
