using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace TayOs.Data;

/// <summary>
/// The migrations-only context for one <see cref="IDbModelBuilderPlugin"/>. Its model is only the plugin's entities, with any
/// platform tables they reference mapped but excluded. It keeps its history in <c>__ef_migrations_&lt;name&gt;</c> in the
/// plugin's schema. The host chooses the provider and migrations assembly through the context options.
/// </summary>
public abstract class PluginMigrationsDbContext : DbContext
{
    private readonly IDbModelBuilderPlugin _plugin;

    protected PluginMigrationsDbContext(DbContextOptions options)
        : this(options, ((IDbContextOptions)options).FindExtension<DbModelPluginsExtension>()?.Plugins.Single()
            ?? throw new InvalidOperationException("A plugin's migrations context needs a model plugin."))
    {
    }

    protected PluginMigrationsDbContext(DbContextOptions options, IDbModelBuilderPlugin plugin) : base(options) =>
        _plugin = plugin;

    private protected static string HistoryTableName(IDbModelBuilderPlugin plugin) => $"__ef_migrations_{plugin.Name}";

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        var relational = optionsBuilder.Options.Extensions.OfType<RelationalOptionsExtension>().SingleOrDefault()
            ?? throw new InvalidOperationException("A plugin's migrations context needs a relational database provider.");
        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(relational
            .WithMigrationsHistoryTableName(HistoryTableName(_plugin))
            .WithMigrationsHistoryTableSchema(_plugin.Schema));
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        PlatformTables.MapForPluginMigrations(modelBuilder);
        DbModelPlugins.Apply(modelBuilder, [_plugin], () =>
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
/// A migrations context for a plugin whose type is available to the factory. Configure the provider and migrations
/// assembly in the options when the migrations do not live with this context.
/// </summary>
public class PluginMigrationsDbContext<TPlugin> : PluginMigrationsDbContext
    where TPlugin : IDbModelBuilderPlugin, new()
{
    private static readonly TPlugin Plugin = new();

    public PluginMigrationsDbContext(DbContextOptions<PluginMigrationsDbContext<TPlugin>> options) : this(options, Plugin)
    {
    }

    internal PluginMigrationsDbContext(DbContextOptions<PluginMigrationsDbContext<TPlugin>> options, TPlugin plugin)
        : base(options, plugin)
    {
    }

    /// <summary>The plugin's migration history table.</summary>
    public static string HistoryTable => HistoryTableName(Plugin);
}

/// <summary>
/// A design-time factory for a plugin's migrations. The host supplies the provider and migrations assembly
/// in <see cref="ConfigureProvider"/>. Adding migrations does not require a database connection.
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

/// <summary>Supplies one plugin's migrations context using the platform's database provider.</summary>
internal sealed class PluginDatabaseMigration<TPlugin>(IDatabaseProvider provider)
    : IDatabaseMigration
    where TPlugin : IDbModelBuilderPlugin, new()
{
    private readonly TPlugin _plugin = new();

    public string Name => _plugin.Name;

    public IReadOnlyCollection<string> DependsOn => _plugin.DependsOn;

    public ValueTask<DbContext> CreateContextAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(provider.CreatePluginMigrationsContext(_plugin));
    }
}
