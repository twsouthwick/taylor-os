using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace TayOs.Data;

public sealed class TayOsDbContextDesignFactory : IDesignTimeDbContextFactory<TayOsDbContext>
{
    public TayOsDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("TAYOS_DESIGN_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "Set TAYOS_DESIGN_CONNECTION_STRING to generate or inspect database migrations.");
        }

        var options = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.UseVector())
            .Options;
        return new TayOsDbContext(options);
    }
}
