// SPDX-License-Identifier: BUSL-1.1
using Helios.Data;
using Helios.Domain;
using Microsoft.EntityFrameworkCore;

namespace Helios.Host.Library;

public sealed record CategoryRow(LibraryCategory Category, int Apps);

/// <summary>The categories apps are filed under. Admins add, rename, and remove them; an app's category is stored by name.</summary>
public sealed class CategoryService(HeliosDbContext db)
{
    public const int MaxLength = 24;

    public async Task<IReadOnlyList<CategoryRow>> ListAsync(CancellationToken ct)
    {
        var categories = await db.LibraryCategories.AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);
        var counts = (await db.LibraryItems.AsNoTracking().GroupBy(i => i.Category).Select(g => new { Name = g.Key, N = g.Count() }).ToListAsync(ct))
            .ToDictionary(x => x.Name, x => x.N, StringComparer.OrdinalIgnoreCase);
        return categories.Select(c => new CategoryRow(c, counts.GetValueOrDefault(c.Name))).ToList();
    }

    public async Task<IReadOnlyList<string>> NamesAsync(CancellationToken ct) =>
        await db.LibraryCategories.AsNoTracking().OrderBy(c => c.Id).Select(c => c.Name).ToListAsync(ct);

    /// <summary>The existing category with this name (any letter case), otherwise the first category. Never a name that doesn't exist.</summary>
    public async Task<string> NormalizeAsync(string? name, CancellationToken ct)
    {
        var names = await NamesAsync(ct);
        return names.FirstOrDefault(n => string.Equals(n, name?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? names.FirstOrDefault() ?? LibraryCategories.App;
    }

    /// <summary>Returns the reason it can't be used, or null if the name is fine.</summary>
    private static string? Problem(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Enter a name for the category.";
        if (name.Trim().Length > MaxLength) return $"A category name can be at most {MaxLength} characters.";
        if (DisplayText.HasHiddenCharacters(name)) return DisplayText.HiddenCharactersMessage;
        return null;
    }

    public async Task<string?> AddAsync(string? name, CancellationToken ct)
    {
        if (Problem(name) is { } problem) return problem;
        name = name!.Trim();
        if (await db.LibraryCategories.AnyAsync(c => c.Name == name, ct)) return "There is already a category with that name.";
        db.LibraryCategories.Add(new LibraryCategory { Name = name });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); return "There is already a category with that name."; } // someone added it at the same moment
        return null;
    }

    /// <summary>Renames a category and the apps filed under it. Returns the reason it couldn't, or null.</summary>
    public async Task<string?> RenameAsync(int id, string? name, CancellationToken ct)
    {
        if (Problem(name) is { } problem) return problem;
        name = name!.Trim();
        var category = await db.LibraryCategories.SingleOrDefaultAsync(c => c.Id == id, ct);
        if (category is null) return "That category doesn't exist.";
        if (await db.LibraryCategories.AnyAsync(c => c.Name == name && c.Id != id, ct)) return "There is already a category with that name.";

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var old = category.Name;
        await db.LibraryItems.Where(i => i.Category == old).ExecuteUpdateAsync(s => s.SetProperty(i => i.Category, name), ct);
        category.Name = name;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); return "There is already a category with that name."; } // the transaction is rolled back when it is disposed
        await tx.CommitAsync(ct);
        return null;
    }

    /// <summary>Removes a category. Refused while apps are filed under it, and for the last one.</summary>
    public async Task<string?> DeleteAsync(int id, CancellationToken ct)
    {
        var category = await db.LibraryCategories.SingleOrDefaultAsync(c => c.Id == id, ct);
        if (category is null) return "That category doesn't exist.";
        if (await db.LibraryItems.AnyAsync(i => i.Category == category.Name, ct)) return "Move its apps to another category first.";
        if (await db.LibraryCategories.CountAsync(ct) <= 1) return "Helios needs at least one category.";
        db.LibraryCategories.Remove(category);
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>Moves every app from one category to another (used before removing a category).</summary>
    public async Task<string?> MoveAppsAsync(int fromId, int toId, CancellationToken ct)
    {
        if (fromId == toId) return "Choose a different category to move them to.";
        var from = await db.LibraryCategories.AsNoTracking().SingleOrDefaultAsync(c => c.Id == fromId, ct);
        var to = await db.LibraryCategories.AsNoTracking().SingleOrDefaultAsync(c => c.Id == toId, ct);
        if (from is null || to is null) return "That category doesn't exist.";
        await db.LibraryItems.Where(i => i.Category == from.Name).ExecuteUpdateAsync(s => s.SetProperty(i => i.Category, to.Name), ct);
        return null;
    }
}
