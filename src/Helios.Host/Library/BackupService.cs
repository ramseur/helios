// SPDX-License-Identifier: BUSL-1.1
using System.IO.Compression;
using Helios.Data;
using Microsoft.EntityFrameworkCore;

namespace Helios.Host.Library;

/// <summary>
/// Makes a backup of Helios's own data: one zip with a consistent copy of the database, taken while Helios keeps running.
/// It leaves out the cookie signing keys (people just sign in again), downloaded providers (install them again from Providers),
/// and logs. Nothing is sent anywhere; the admin downloads the file.
/// </summary>
public sealed class BackupService(HeliosDbContext db, HostInfo host, TimeProvider clock)
{
    public async Task<(byte[] Zip, string FileName)> CreateAsync(CancellationToken ct)
    {
        var when = clock.GetUtcNow();
        var copy = Path.Combine(host.DataFolder, $"backup-{Guid.NewGuid():N}.tmp");
        try
        {
            // VACUUM INTO writes a complete, consistent copy even while the database is in use.
            await db.Database.ExecuteSqlAsync($"VACUUM INTO {copy}", ct);

            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                zip.CreateEntryFromFile(copy, "helios.db", CompressionLevel.Optimal);
                var readme = zip.CreateEntry("README.txt");
                await using var writer = new StreamWriter(readme.Open());
                await writer.WriteAsync(ReadMe(when));
            }

            return (stream.ToArray(), $"helios-backup-{when:yyyyMMdd-HHmm}.zip");
        }
        finally
        {
            try { File.Delete(copy); } catch (IOException) { /* a leftover .tmp in the data folder is harmless */ }
        }
    }

    private static string ReadMe(DateTimeOffset when) => $"""
        Helios backup, made {when:yyyy-MM-dd HH:mm} UTC

        What is inside
        - helios.db: accounts (with hashed passwords), who accepted the Legal Notice, the apps (their folders,
          what runs them and approved build fingerprints), statements, installed provider records, and check results.

        What is not inside
        - Cookie signing keys. After a restore everyone signs in again.
        - The HTTPS certificate and its private key. Install it again under Admin > Security.
        - Downloaded providers. Install them again from Manage Library > Providers.
        - Your apps and game files. Helios never copies them; they stay where they are.

        To restore
        1. Stop Helios.
        2. Replace data/helios.db with the helios.db from this zip (keep a copy of the old one).
        3. Start Helios.

        Keep this file private: it contains everyone's hashed passwords.
        """;
}
