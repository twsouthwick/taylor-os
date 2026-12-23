using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace TayOs.Data;

/// <summary>
/// Builds the platform <see cref="TayOsDbContext"/> model for <c>dotnet ef</c> and the pending-model-changes test.
/// Add model contributions in <see cref="CreateOptions"/> so both see the same model.
/// </summary>
internal sealed class TayOsDbContextDesignFactory : IDesignTimeDbContextFactory<TayOsDbContext>
{
    // Adding, listing and scripting migrations don't connect, so a placeholder is enough unless a command needs a database.
    private const string PlaceholderConnectionString = "Host=127.0.0.1;Database=taylordb";

    public TayOsDbContext CreateDbContext(string[] args) => new(CreateOptions());

    public static DbContextOptions<TayOsDbContext> CreateOptions()
    {
        var connectionString = Environment.GetEnvironmentVariable("TAYOS_DESIGN_CONNECTION_STRING");
        return new DbContextOptionsBuilder<TayOsDbContext>()
            .UseNpgsql(
                string.IsNullOrWhiteSpace(connectionString) ? PlaceholderConnectionString : connectionString,
                npgsql => npgsql.UseVector())
            .Options;
    }
}
