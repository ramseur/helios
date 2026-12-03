// SPDX-License-Identifier: BUSL-1.1
using Helios.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Helios.Tests.Integration;

/// <summary>Upgrading a database made before apps had their own folder keeps every app, its folder and its category, and renames the old audit areas.</summary>
public sealed class MigrationTests : IDisposable
{
    private const string LastMigrationBefore = "20261104013221_AddLibraryCategories";
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-migrate-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private HeliosDbContext Open() =>
        new(new DbContextOptionsBuilder<HeliosDbContext>().UseSqlite($"Data Source={Path.Combine(_dir, "helios.db")}").Options);

    [Fact]
    public void An_old_library_becomes_apps_with_their_own_folder_and_old_audit_areas_are_renamed()
    {
        var root = Path.Combine(_dir, "Games");
        using (var db = Open())
        {
            db.Database.GetService<IMigrator>().Migrate(LastMigrationBefore);
            db.Database.ExecuteSqlRaw(
                "INSERT INTO LibraryRoots (Id, Path, Label, CreatedAt) VALUES (1, {0}, 'Games', '2026-11-03 10:00:00+00:00')", root);
            db.Database.ExecuteSqlRaw(
                "INSERT INTO LibraryItems (Id, Name, Kind, RootId, RelativePath, System, Category, ProviderId, AddedAt, LastTestOutcome, LastTestMessage) " +
                "VALUES (7, 'Hollow Meridian', 'GameFolder', 1, 'Hollow Meridian', 'ps5', 'Game', 'sharpemu', '2026-11-03 10:05:00+00:00', 'Passed', 'ok')");
            db.Database.ExecuteSqlRaw(
                "INSERT INTO AuditEntries (At, Actor, Area, Tone, Action) VALUES " +
                "('2026-11-03 10:00:00', 'admin', 'Emulators', 'ok', 'Installed an emulator'), " +
                "('2026-11-03 10:01:00', 'admin', 'Playing', 'ok', 'Started an app'), " +
                "('2026-11-03 10:02:00', 'admin', 'Library', 'ok', 'Added an app')");
        }

        using (var db = Open())
        {
            db.Database.Migrate();

            var item = db.LibraryItems.Single();
            Assert.Equal(7, item.Id);
            Assert.Equal("Hollow Meridian", item.Name);
            Assert.Equal("Game", item.Category);
            Assert.Equal(Path.GetFullPath(Path.Combine(root, "Hollow Meridian")), Path.GetFullPath(item.AppFolder));
            Assert.Null(item.RunsWith);          // it ran with an emulator that is gone: an admin chooses again
            Assert.Null(item.BuildFingerprint);
            Assert.Null(item.LastCheckOutcome);  // an old test launch says nothing about the new way of running

            Assert.Equal(["Apps", "Library", "Providers"], db.AuditEntries.Select(e => e.Area).OrderBy(a => a).ToList());
            Assert.Empty(db.AppStatements);

            var tables = db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'table'").ToList();
            Assert.DoesNotContain("LibraryRoots", tables);
            Assert.DoesNotContain("ProviderChecks", tables);
        }
    }

    [Fact]
    public void Duplicate_active_statements_and_open_sessions_from_before_are_cleaned_up_so_the_new_rules_can_be_made()
    {
        const string Before = "20261123094813_AppSlots";
        using (var db = Open())
        {
            db.Database.GetService<IMigrator>().Migrate(Before);
            db.Database.ExecuteSqlRaw("INSERT INTO Users (Id, UserName, PasswordHash, IsAdmin, MustChangePassword, SecurityStamp, CreatedAt, Theme) VALUES (1, 'sam', 'x', 0, 0, 's', '2026-11-23 10:00:00+00:00', '')");
            db.Database.ExecuteSqlRaw("INSERT INTO LibraryItems (Id, Name, Category, AppFolder, AddedAt) VALUES (1, 'One', 'App', 'C:\a', '2026-11-23 10:00:00+00:00'), (2, 'Two', 'App', 'C:\b', '2026-11-23 10:00:00+00:00')");
            db.Database.ExecuteSqlRaw("INSERT INTO AppStatements (Id, ItemId, UserId, StatedAt, NoticeVersion) VALUES (1, 1, 1, '2026-11-23 10:01:00+00:00', 'v'), (2, 1, 1, '2026-11-23 10:01:01+00:00', 'v')");
            db.Database.ExecuteSqlRaw("INSERT INTO AppSessions (Id, UserId, ItemId, StartedAt) VALUES (1, 1, 1, '2026-11-23 10:02:00+00:00'), (2, 1, 2, '2026-11-23 10:03:00+00:00')");
        }

        using (var db = Open())
        {
            db.Database.Migrate();
            Assert.Equal([1], db.AppStatements.Where(s => s.RevokedAt == null).Select(s => s.Id).ToList()); // the oldest stays active
            Assert.Equal([2], db.AppSessions.Where(s => s.EndedAt == null).Select(s => s.Id).ToList());     // the newest stays open

            // and the database now refuses a second one
            db.Database.ExecuteSqlRaw("INSERT INTO AppStatements (Id, ItemId, UserId, AppName, UserName, StatedAt, NoticeVersion) VALUES (3, 2, 1, 'Two', 'sam', '2026-11-23 11:00:00+00:00', 'v')");
            Assert.ThrowsAny<Exception>(() => db.Database.ExecuteSqlRaw("INSERT INTO AppStatements (Id, ItemId, UserId, AppName, UserName, StatedAt, NoticeVersion) VALUES (4, 2, 1, 'Two', 'sam', '2026-11-23 11:00:01+00:00', 'v')"));
            Assert.ThrowsAny<Exception>(() => db.Database.ExecuteSqlRaw("INSERT INTO AppSessions (Id, UserId, ItemId, StartedAt) VALUES (3, 1, 1, '2026-11-23 11:00:00+00:00')"));
        }
    }

    [Fact]
    public void Statements_and_acceptances_from_before_get_their_names_and_then_survive_removing_the_app_or_the_person()
    {
        const string Before = "20261123203551_OneActiveStatementAndOpenSession";
        using (var db = Open())
        {
            db.Database.GetService<IMigrator>().Migrate(Before);
            db.Database.ExecuteSqlRaw("INSERT INTO Users (Id, UserName, PasswordHash, IsAdmin, MustChangePassword, SecurityStamp, CreatedAt, Theme) VALUES (1, 'admin', 'x', 1, 0, 's', '2026-11-23 10:00:00+00:00', ''), (2, 'sam', 'x', 0, 0, 's', '2026-11-23 10:00:00+00:00', '')");
            db.Database.ExecuteSqlRaw("INSERT INTO LibraryItems (Id, Name, Category, AppFolder, AddedAt) VALUES (1, 'One', 'App', 'C:\a', '2026-11-23 10:00:00+00:00')");
            db.Database.ExecuteSqlRaw("INSERT INTO TermsAcceptances (Id, UserId, AcceptedAt, LegalVersion) VALUES (1, 2, '2026-11-23 10:01:00+00:00', 'v')");
            db.Database.ExecuteSqlRaw("INSERT INTO AppStatements (Id, ItemId, UserId, StatedAt, NoticeVersion) VALUES (1, 1, 2, '2026-11-23 10:02:00+00:00', 'v')");
            db.Database.ExecuteSqlRaw("INSERT INTO AppStatements (Id, ItemId, UserId, StatedAt, NoticeVersion, RevokedAt, RevokedByUserId) VALUES (2, 1, 2, '2026-11-23 10:03:00+00:00', 'v', '2026-11-23 10:04:00+00:00', 1)");
            db.Database.ExecuteSqlRaw("INSERT INTO AppStatements (Id, ItemId, UserId, StatedAt, NoticeVersion, RevokedAt, RevokedByUserId) VALUES (3, 1, 2, '2026-11-23 10:05:00+00:00', 'v', '2026-11-23 10:06:00+00:00', 2)");
        }

        using (var db = Open())
        {
            db.Database.Migrate();
            var rows = db.AppStatements.OrderBy(s => s.Id).ToList();
            Assert.All(rows, s => { Assert.Equal("One", s.AppName); Assert.Equal("sam", s.UserName); });
            Assert.Equal([null, "Revoked by an admin", "Withdrawn by the person"], rows.Select(s => s.EndReason).ToList());
            Assert.Equal("sam", db.TermsAcceptances.Single().UserName);

            // removing the app and then the person leaves the records, unlinked
            db.Database.ExecuteSqlRaw("DELETE FROM LibraryItems WHERE Id = 1");
            db.Database.ExecuteSqlRaw("DELETE FROM Users WHERE Id = 2");
            db.ChangeTracker.Clear(); // the rows above were read before the delete, so read them again
            Assert.Equal(3, db.AppStatements.Count());
            Assert.All(db.AppStatements.AsNoTracking().ToList(), s => { Assert.Null(s.ItemId); Assert.Null(s.UserId); Assert.Equal("One", s.AppName); });
            var accepted = db.TermsAcceptances.AsNoTracking().Single();
            Assert.Null(accepted.UserId);
            Assert.Equal("sam", accepted.UserName);
        }
    }
}

