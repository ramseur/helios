// SPDX-License-Identifier: BUSL-1.1
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Data;

public static class DataServiceCollectionExtensions
{
    /// <summary>Registers the SQLite database at <paramref name="databasePath"/> in WAL mode.</summary>
    public static IServiceCollection AddHeliosData(this IServiceCollection services, string databasePath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            ForeignKeys = true,
            DefaultTimeout = 10,
        }.ToString();

        // Anything registered as an EF Core interceptor (the host adds one that forgets launch grants when access may have been taken away) is picked up here.
        services.AddDbContext<HeliosDbContext>((sp, o) => o.UseSqlite(connectionString).AddInterceptors(sp.GetServices<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>()));
        return services;
    }

    /// <summary>Applies pending migrations and turns on WAL so readers don't block the writer.</summary>
    public static async Task MigrateHeliosDataAsync(this IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
    }
}
