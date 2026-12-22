using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Netrix.Data.Vault;

namespace Netrix.Data;

public static class DataServiceCollectionExtensions
{
    /// <summary>Registers the SQLite database at <paramref name="databasePath"/> and the data services.</summary>
    public static IServiceCollection AddNetrixData(this IServiceCollection services, string databasePath)
    {
        services.AddDbContextFactory<NetrixDbContext>(o => o.UseSqlite($"Data Source={databasePath}"));
        services.AddSingleton<VaultService>();
        services.AddSingleton<SiteRepository>();
        services.AddSingleton<Vault.VaultBackup>();
        return services;
    }

    /// <summary>
    /// Brings the database schema up to date. A database created by the Phase 0 build
    /// (no migration history, no real data) is renamed aside and recreated.
    /// </summary>
    public static async Task InitializeNetrixDataAsync(this IServiceProvider provider, string databasePath)
    {
        if (File.Exists(databasePath) && !await HasMigrationHistoryAsync(databasePath))
        {
            SqliteConnection.ClearAllPools();
            File.Move(databasePath, databasePath + $".phase0-{DateTime.Now:yyyyMMddHHmmss}.bak");
        }

        var factory = provider.GetRequiredService<IDbContextFactory<NetrixDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        if (!(await db.Database.GetPendingMigrationsAsync()).Any()) return;
        // The database is about to change shape: keep a copy, in case it goes wrong half-way.
        DatabaseBackup.Create(databasePath, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "backups"), "before-upgrade");
        await db.Database.MigrateAsync();
    }

    private static async Task<bool> HasMigrationHistoryAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly");
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='__EFMigrationsHistory'";
        var exists = (long)(await cmd.ExecuteScalarAsync() ?? 0L) > 0;
        await connection.CloseAsync();
        SqliteConnection.ClearPool(connection);
        return exists;
    }
}
