// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Microsoft.EntityFrameworkCore;

namespace Helios.Data;

public sealed class HeliosDbContext(DbContextOptions<HeliosDbContext> options) : DbContext(options)
{
    public DbSet<HostUser> Users => Set<HostUser>();
    public DbSet<TermsAcceptance> TermsAcceptances => Set<TermsAcceptance>();
    public DbSet<InstalledProviderVersion> InstalledProviders => Set<InstalledProviderVersion>();
    public DbSet<LibraryItem> LibraryItems => Set<LibraryItem>();
    public DbSet<AppStatement> AppStatements => Set<AppStatement>();
    public DbSet<AppSession> AppSessions => Set<AppSession>();
    public DbSet<LibraryCategory> LibraryCategories => Set<LibraryCategory>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<HostSetting> HostSettings => Set<HostSetting>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<HostUser>(e =>
        {
            e.HasIndex(u => u.UserName).IsUnique();
            e.Property(u => u.UserName).HasMaxLength(64).UseCollation("NOCASE");
            e.Property(u => u.Theme).HasMaxLength(8).HasDefaultValue("");
        });

        model.Entity<InstalledProviderVersion>(e =>
        {
            e.Property(p => p.ProviderId).HasMaxLength(64);
            e.Property(p => p.Version).HasMaxLength(128);
            e.Property(p => p.AssetName).HasMaxLength(256);
            e.Property(p => p.Sha256).HasMaxLength(64);
            e.Property(p => p.Integrity).HasConversion<string>().HasMaxLength(32);
            e.HasIndex(p => new { p.ProviderId, p.Version, p.AssetName }).IsUnique();
            e.HasIndex(p => p.ProviderId);
        });

        model.Entity<LibraryItem>(e =>
        {
            e.Property(i => i.Name).HasMaxLength(160);
            e.Property(i => i.Category).HasMaxLength(32).HasDefaultValue("App");
            e.Property(i => i.AppFolder).HasMaxLength(1024).UseCollation("NOCASE");
            e.HasIndex(i => i.AppFolder).IsUnique();
            e.HasIndex(i => i.AppSlot).IsUnique(); // each app has its own app port; null (not opened yet) is allowed many times
            e.Property(i => i.RunsWith).HasMaxLength(64);
            e.Property(i => i.BuildFingerprint).HasMaxLength(64);
            e.Property(i => i.DataFolder).HasMaxLength(1024);
            e.Property(i => i.DataFingerprint).HasMaxLength(64);
            e.Property(i => i.LastCheckOutcome).HasConversion<string>().HasMaxLength(16);
            e.Property(i => i.LastCheckMessage).HasMaxLength(2000);
            e.HasOne<HostUser>().WithMany().HasForeignKey(i => i.OwnerUserId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<HostUser>().WithMany().HasForeignKey(i => i.OperatorUserId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<HostUser>().WithMany().HasForeignKey(i => i.BuildApprovedByUserId).OnDelete(DeleteBehavior.SetNull);
        });

        model.Entity<AppStatement>(e =>
        {
            e.Property(s => s.NoticeVersion).HasMaxLength(32);
            e.HasIndex(s => new { s.ItemId, s.UserId });
            // A person has at most one active statement for an app, so a double submit can't leave one behind when an admin revokes the other.
            e.HasIndex(s => new { s.ItemId, s.UserId }).IsUnique().HasFilter("\"RevokedAt\" IS NULL").HasDatabaseName("IX_AppStatements_OneActive");
            e.Property(s => s.AppName).HasMaxLength(200);
            e.Property(s => s.UserName).HasMaxLength(64);
            e.Property(s => s.EndReason).HasMaxLength(100);
            // A statement is a record of who said what about which app, so it outlives both: removing the app or the person only clears the link (the names stay on the row).
            e.HasOne<LibraryItem>().WithMany().HasForeignKey(s => s.ItemId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<HostUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<HostUser>().WithMany().HasForeignKey(s => s.RevokedByUserId).OnDelete(DeleteBehavior.SetNull);
        });

        model.Entity<AppSession>(e =>
        {
            e.Property(x => x.BuildFingerprint).HasMaxLength(64);
            e.Property(x => x.EndReason).HasMaxLength(100);
            e.HasIndex(x => new { x.UserId, x.EndedAt });
            // One open session per person (the MVP runs one app at a time), so ending a session ends the only token that works.
            e.HasIndex(x => x.UserId).IsUnique().HasFilter("\"EndedAt\" IS NULL").HasDatabaseName("IX_AppSessions_OneOpen");
            e.HasOne<LibraryItem>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<HostUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<LibraryCategory>(e =>
        {
            e.Property(c => c.Name).HasMaxLength(24).UseCollation("NOCASE");
            e.HasIndex(c => c.Name).IsUnique();
            e.HasData(new LibraryCategory { Id = 1, Name = "App" }, new LibraryCategory { Id = 2, Name = "Game" });
        });

        model.Entity<AuditEntry>(e =>
        {
            e.Property(a => a.Actor).HasMaxLength(64);
            e.Property(a => a.Area).HasMaxLength(16);
            e.Property(a => a.Tone).HasMaxLength(8);
            e.Property(a => a.Action).HasMaxLength(200);
            e.Property(a => a.Details).HasMaxLength(1000);
            e.HasIndex(a => a.At);
        });

        model.Entity<HostSetting>(e =>
        {
            e.HasKey(h => h.Key);
            e.Property(h => h.Key).HasMaxLength(64);
            e.Property(h => h.Value).HasMaxLength(256);
        });

        model.Entity<TermsAcceptance>(e =>
        {
            e.Property(t => t.LegalVersion).HasMaxLength(32);
            e.Property(t => t.UserName).HasMaxLength(64);
            // The record that someone accepted the notice outlives their account.
            e.HasOne<HostUser>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(t => new { t.UserId, t.LegalVersion });
        });
    }
}
