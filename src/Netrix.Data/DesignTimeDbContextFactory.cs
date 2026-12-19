using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Netrix.Data;

/// <summary>Used only by "dotnet ef" when creating migrations.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<NetrixDbContext>
{
    public NetrixDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<NetrixDbContext>().UseSqlite("Data Source=design-time.db").Options);
}
