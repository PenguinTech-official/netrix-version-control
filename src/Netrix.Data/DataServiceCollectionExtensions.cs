using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Netrix.Data;

public static class DataServiceCollectionExtensions
{
    /// <summary>Registers the SQLite database at <paramref name="databasePath"/>.</summary>
    public static IServiceCollection AddNetrixData(this IServiceCollection services, string databasePath)
    {
        services.AddDbContextFactory<NetrixDbContext>(o => o.UseSqlite($"Data Source={databasePath}"));
        return services;
    }

    /// <summary>
    /// Creates the database if missing. Phase 1 switches this to EF migrations
    /// before any real customer data is stored.
    /// </summary>
    public static async Task InitializeNetrixDataAsync(this IServiceProvider provider)
    {
        var factory = provider.GetRequiredService<IDbContextFactory<NetrixDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
    }
}
