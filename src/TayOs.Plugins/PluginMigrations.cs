using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace TayOs.Data;

/// <summary>
/// The migrations-only context for one <see cref="IDbModelBuilderPlugin"/>. Its model is only the plugin's entities, with any
/// platform tables they reference mapped but excluded. It keeps its history in <c>__ef_migrations_&lt;name&gt;</c> in the
/// plugin's schema and takes its migrations from the plugin's assembly.
/// </summary>
public class PluginMigrationsDbContext<TPlugin> : DbContext
    where TPlugin : IDbModelBuilderPlugin, new()
{
    private static readonly TPlugin Plugin = new();

    public PluginMigrationsDbContext(DbContextOptions<PluginMigrationsDbContext<TPlugin>> options)
        : base(options)
    {
    }

    /// <summary>The plugin's migration history table.</summary>
    public static string HistoryTable => $"__ef_migrations_{Plugin.Name}";

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        var relational = optionsBuilder.Options.Extensions.OfType<RelationalOptionsExtension>().SingleOrDefault()
            ?? throw new InvalidOperationException("A plugin's migrations context needs a relational database provider.");
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(relational
            .WithMigrationsHistoryTableName(HistoryTable)
            .WithMigrationsHistoryTableSchema(Plugin.Schema)
            .WithMigrationsAssembly(typeof(TPlugin).Assembly.GetName().Name));
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        PlatformTables.MapForPluginMigrations(modelBuilder);
        DbModelPlugins.Apply(modelBuilder, [Plugin], () =>
        {
            var platform = new ModelBuilder(ConventionSet.CreateConventionSet(this));
            PlatformTables.MapForPluginMigrations(platform);
            return platform;
        });
        foreach (var entityType in modelBuilder.Model.GetEntityTypes().Where(type => type.PluginName() is null))
        {
            entityType.SetIsTableExcludedFromMigrations(true);
        }

        DbModelPlugins.ValidateReferences(modelBuilder.Model);
    }
}

/// <summary>
/// The design-time factory for a plugin's migrations, so <c>dotnet ef migrations add</c> works on the plugin project. The
/// plugin supplies the database provider; adding migrations doesn't connect, so a placeholder connection string is enough.
/// </summary>
public abstract class PluginMigrationsDesignFactory<TPlugin> : IDesignTimeDbContextFactory<PluginMigrationsDbContext<TPlugin>>
    where TPlugin : IDbModelBuilderPlugin, new()
{
    public PluginMigrationsDbContext<TPlugin> CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PluginMigrationsDbContext<TPlugin>>();
        ConfigureProvider(options);
        return new PluginMigrationsDbContext<TPlugin>(options.Options);
    }

    protected abstract void ConfigureProvider(DbContextOptionsBuilder options);
}

/// <summary>Applies one plugin's pending migrations with the platform's database provider.</summary>
internal sealed class PluginDatabaseMigration<TPlugin>(IDatabaseProvider provider, ILogger<PluginDatabaseMigration<TPlugin>> logger)
    : IDatabaseMigration
    where TPlugin : IDbModelBuilderPlugin, new()
{
    private readonly TPlugin _plugin = new();

    public string Name => _plugin.Name;

    public IReadOnlyCollection<string> DependsOn => _plugin.DependsOn;

    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var options = new DbContextOptionsBuilder<PluginMigrationsDbContext<TPlugin>>();
        provider.Configure(options);
        await using var db = new PluginMigrationsDbContext<TPlugin>(options.Options);
        var migrator = db.GetService<IMigrator>();
        foreach (var migration in await db.Database.GetPendingMigrationsAsync(cancellationToken))
        {
            logger.LogInformation("Applying {Plugin} migration {Migration}.", Name, migration);
            await migrator.MigrateAsync(migration, cancellationToken);
        }
    }
}

public static class DbModelPluginRegistration
{
    /// <summary>
    /// Adds <typeparamref name="TPlugin"/>'s entities to the shared model and registers its migrations, which the startup
    /// migrator applies after the platform and after any migrations the plugin depends on.
    /// </summary>
    public static IServiceCollection AddDbModelPlugin<TPlugin>(this IServiceCollection services)
        where TPlugin : class, IDbModelBuilderPlugin, new()
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDbModelBuilderPlugin, TPlugin>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDatabaseMigration, PluginDatabaseMigration<TPlugin>>());
        return services;
    }
}
