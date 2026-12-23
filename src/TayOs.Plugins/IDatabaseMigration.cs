using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

/// <summary>A set of database migrations that the startup migrator applies after the platform schema.</summary>
public interface IDatabaseMigration
{
    /// <summary>A stable name that other contributions use in <see cref="DependsOn"/>.</summary>
    string Name { get; }

    /// <summary>Names of the contributions that must be migrated first. The platform schema is always migrated first.</summary>
    IReadOnlyCollection<string> DependsOn { get; }

    /// <summary>Creates the migrations-only context for the startup migrator to apply and dispose.</summary>
    ValueTask<DbContext> CreateContextAsync(CancellationToken cancellationToken);
}

/// <summary>Configures the platform's database provider and connection for a plugin's migrations context.</summary>
public interface IDatabaseProvider
{
    void Configure(DbContextOptionsBuilder options);

    /// <summary>Creates the provider's migrations context for the given plugin.</summary>
    DbContext CreatePluginMigrationsContext<TPlugin>(TPlugin plugin) where TPlugin : IDbModelBuilderPlugin, new()
    {
        var options = new DbContextOptionsBuilder<PluginMigrationsDbContext<TPlugin>>();
        Configure(options);
        return new PluginMigrationsDbContext<TPlugin>(options.Options, plugin);
    }
}
