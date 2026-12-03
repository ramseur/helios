// SPDX-License-Identifier: BUSL-1.1
using Helios.Data;
using Helios.Domain;
using Microsoft.EntityFrameworkCore;

namespace Helios.Host.Library;

/// <summary>A statement as the pages show it.</summary>
public sealed record StatementRow(int Id, int ItemId, string AppName, int UserId, string UserName, DateTimeOffset StatedAt, string NoticeVersion);

/// <summary>A person on the host and their current statement for one app, if any.</summary>
public sealed record PersonStatement(int UserId, string UserName, StatementRow? Statement);

/// <summary>
/// Each person's statement that they own or license an app, made once per app before first opening it. Helios records the statement; it can't check
/// it, and it is not proof. Revoking (an admin) or withdrawing (the person) keeps the row with when and by whom, and Helios asks again.
/// </summary>
public sealed class StatementService(HeliosDbContext db, TimeProvider clock)
{
    public Task<bool> HasActiveAsync(int itemId, int userId, CancellationToken ct) =>
        db.AppStatements.AnyAsync(s => s.ItemId == itemId && s.UserId == userId && s.RevokedAt == null, ct);

    /// <summary>Records the statement. Returns false if the person already has an active one for this app (nothing is added).</summary>
    public async Task<bool> StateAsync(int itemId, int userId, CancellationToken ct)
    {
        if (await HasActiveAsync(itemId, userId, ct)) return false;
        // The names are copied onto the record: it outlives the app and the person, and must still say who said what about which app.
        var appName = await db.LibraryItems.AsNoTracking().Where(i => i.Id == itemId).Select(i => i.Name).FirstOrDefaultAsync(ct) ?? "";
        var userName = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.UserName).FirstOrDefaultAsync(ct) ?? "";
        db.AppStatements.Add(new AppStatement { ItemId = itemId, UserId = userId, AppName = appName, UserName = userName, StatedAt = clock.GetUtcNow(), NoticeVersion = LegalNotice.CurrentVersion });
        try { await db.SaveChangesAsync(ct); return true; }
        catch (DbUpdateException)
        {
            // A second submit got there first (the database allows one active statement per person and app): the person already has one.
            db.ChangeTracker.Clear();
            return false;
        }
    }

    /// <summary>Every person on the host, with their active statement for this app (or none), by name.</summary>
    public async Task<IReadOnlyList<PersonStatement>> ForAppAsync(int itemId, CancellationToken ct)
    {
        var active = (await ActiveAsync(s => s.ItemId == itemId, ct)).GroupBy(s => s.UserId).ToDictionary(g => g.Key, g => g.First());
        var people = await db.Users.AsNoTracking().Select(u => new { u.Id, u.UserName }).ToListAsync(ct);
        return people.Select(p => new PersonStatement(p.Id, p.UserName, active.GetValueOrDefault(p.Id)))
            .OrderBy(p => p.UserName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>A person's active statements, by app name.</summary>
    public async Task<IReadOnlyList<StatementRow>> ForPersonAsync(int userId, CancellationToken ct) =>
        (await ActiveAsync(s => s.UserId == userId, ct)).OrderBy(s => s.AppName, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>An admin revokes an active statement for this app. Returns the statement revoked, or null if there was none.</summary>
    public Task<StatementRow?> RevokeAsync(int statementId, int itemId, int adminId, CancellationToken ct) =>
        EndAsync(statementId, s => s.ItemId == itemId, adminId, "Revoked by an admin", ct);

    /// <summary>A person withdraws one of their own active statements. Someone else's is never touched.</summary>
    public Task<StatementRow?> WithdrawAsync(int statementId, int userId, CancellationToken ct) =>
        EndAsync(statementId, s => s.UserId == userId, userId, "Withdrawn by the person", ct);

    private async Task<StatementRow?> EndAsync(int statementId, Func<AppStatement, bool> allowed, int byUserId, string reason, CancellationToken ct)
    {
        var statement = await db.AppStatements.FirstOrDefaultAsync(s => s.Id == statementId && s.RevokedAt == null, ct);
        if (statement is null || !allowed(statement)) return null;
        var row = (await ActiveAsync(s => s.Id == statementId, ct)).Single();
        var now = clock.GetUtcNow();
        // Every active statement this person has for the app ends together, so none can be left behind.
        foreach (var active in await db.AppStatements.Where(s => s.ItemId == statement.ItemId && s.UserId == statement.UserId && s.RevokedAt == null).ToListAsync(ct))
        {
            active.RevokedAt = now;
            active.RevokedByUserId = byUserId;
            active.EndReason = reason;
        }
        await db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>Active statements matching the filter, with app and person names. The filter runs in SQL, before the rows are shaped.</summary>
    private async Task<List<StatementRow>> ActiveAsync(System.Linq.Expressions.Expression<Func<AppStatement, bool>> filter, CancellationToken ct)
    {
        var rows = await (from s in db.AppStatements.AsNoTracking().Where(filter)
                          where s.RevokedAt == null
                          join i in db.LibraryItems on s.ItemId equals i.Id
                          join u in db.Users on s.UserId equals u.Id
                          select new { s.Id, s.ItemId, i.Name, s.UserId, u.UserName, s.StatedAt, s.NoticeVersion }).ToListAsync(ct);
        return rows.Select(r => new StatementRow(r.Id, r.ItemId!.Value, r.Name, r.UserId!.Value, r.UserName, r.StatedAt, r.NoticeVersion)).ToList();
    }
}
