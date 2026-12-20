using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace TayOs.Data;

public static class DbModelPluginOptions
{
    /// <summary>Runs <paramref name="plugins"/> when <see cref="TayOsDbContextBase"/> builds its model, in this order.</summary>
    public static DbContextOptionsBuilder UseModelPlugins(this DbContextOptionsBuilder options, IEnumerable<IDbModelBuilderPlugin> plugins)
    {
        ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(new DbModelPluginsExtension([.. plugins]));
        return options;
    }

    /// <inheritdoc cref="UseModelPlugins(DbContextOptionsBuilder, IEnumerable{IDbModelBuilderPlugin})"/>
    public static DbContextOptionsBuilder<TContext> UseModelPlugins<TContext>(this DbContextOptionsBuilder<TContext> options,
        IEnumerable<IDbModelBuilderPlugin> plugins)
        where TContext : TayOsDbContextBase =>
        (DbContextOptionsBuilder<TContext>)((DbContextOptionsBuilder)options).UseModelPlugins(plugins);
}

/// <summary>
/// Carries the model plugins on the context options. Contexts with different plugins get different internal service
/// providers, so each plugin set builds and caches its own model.
/// </summary>
internal sealed class DbModelPluginsExtension(IReadOnlyList<IDbModelBuilderPlugin> plugins) : IDbContextOptionsExtension
{
    public IReadOnlyList<IDbModelBuilderPlugin> Plugins => plugins;

    public DbContextOptionsExtensionInfo Info => field ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services)
    {
    }

    public void Validate(IDbContextOptions options)
    {
        var duplicate = plugins.GroupBy(plugin => plugin.Name, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidOperationException($"More than one database model plugin is named '{duplicate.Key}'.");
        }
    }

    private sealed class ExtensionInfo(DbModelPluginsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        private new DbModelPluginsExtension Extension => (DbModelPluginsExtension)base.Extension;

        public override bool IsDatabaseProvider => false;

        public override string LogFragment =>
            $"ModelPlugins=[{string.Join(", ", Extension.Plugins.Select(plugin => plugin.Name))}] ";

        public override int GetServiceProviderHashCode()
        {
            var hash = new HashCode();
            foreach (var plugin in Extension.Plugins)
            {
                hash.Add(plugin.GetType());
            }
            return hash.ToHashCode();
        }

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) =>
            other is ExtensionInfo info
            && info.Extension.Plugins.Select(plugin => plugin.GetType()).SequenceEqual(Extension.Plugins.Select(plugin => plugin.GetType()));

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
            for (var i = 0; i < Extension.Plugins.Count; i++)
            {
                debugInfo[$"TayOs:ModelPlugin:{i}"] = Extension.Plugins[i].GetType().FullName ?? Extension.Plugins[i].Name;
            }
        }
    }
}

internal static class DbModelPlugins
{
    /// <summary>The annotation that names the plugin an entity type belongs to.</summary>
    internal const string PluginAnnotation = "TayOs:ModelPlugin";

    internal static IReadOnlyList<IDbModelBuilderPlugin> From(DbContextOptions options) =>
        options.FindExtension<DbModelPluginsExtension>()?.Plugins ?? [];

    /// <summary>
    /// Runs <paramref name="plugins"/> in order and marks each entity type as the plugin's that configures it, in that
    /// plugin's schema. Ownership doesn't depend on registration order or relationship discovery: each plugin first runs
    /// alone on a platform model from <paramref name="platform"/>, and an entity two plugins configure is rejected.
    /// </summary>
    internal static void Apply(ModelBuilder modelBuilder, IReadOnlyCollection<IDbModelBuilderPlugin> plugins,
        Func<ModelBuilder> platform)
    {
        var platformTypes = modelBuilder.Model.GetEntityTypes().Select(type => type.Name).ToHashSet(StringComparer.Ordinal);
        var owners = new Dictionary<string, IDbModelBuilderPlugin>(StringComparer.Ordinal);
        foreach (var plugin in plugins)
        {
            if (string.IsNullOrWhiteSpace(plugin.Name))
            {
                throw new InvalidOperationException($"Database model plugin {plugin.GetType().Name} needs a name.");
            }

            var alone = platform();
            plugin.Configure(alone);
            foreach (var entityType in alone.Model.GetEntityTypes().Where(type => !platformTypes.Contains(type.Name) && IsConfigured(type)))
            {
                if (owners.TryGetValue(entityType.Name, out var other) && other != plugin)
                {
                    throw new InvalidOperationException(
                        $"Database model plugins '{other.Name}' and '{plugin.Name}' both configure {entityType.DisplayName()}. " +
                        "A plugin can't reference or configure another plugin's entities.");
                }
                owners[entityType.Name] = plugin;
            }
        }

        foreach (var plugin in plugins)
        {
            plugin.Configure(modelBuilder);
        }

        foreach (var entityType in modelBuilder.Model.GetEntityTypes().Where(type => !platformTypes.Contains(type.Name)))
        {
            if (owners.TryGetValue(entityType.Name, out var owner))
            {
                Own(entityType, owner);
                continue;
            }

            // EF adds entity types such as many-to-many join entities by convention. They belong to the plugin whose
            // entities they join; anything else is an entity no plugin configures.
            var principals = entityType.GetForeignKeys()
                .Select(key => owners.GetValueOrDefault(key.PrincipalEntityType.Name)?.Name).Distinct().ToArray();
            if (principals is not [{ } joined])
            {
                throw new InvalidOperationException(
                    $"No registered database model plugin configures {entityType.DisplayName()}, which a plugin reaches.");
            }
            entityType.SetAnnotation(PluginAnnotation, joined);
        }
    }

    private static bool IsConfigured(IMutableEntityType entityType) =>
        ((IConventionEntityType)entityType).GetConfigurationSource() != ConfigurationSource.Convention;

    private static void Own(IMutableEntityType entityType, IDbModelBuilderPlugin plugin)
    {
        entityType.SetAnnotation(PluginAnnotation, plugin.Name);
        if (plugin.Schema is { } schema && entityType.BaseType is null && !entityType.IsOwned() && entityType.GetSchema() is null)
        {
            entityType.SetSchema(schema);
        }
    }

    /// <summary>Rejects platform entities that reference plugin entities and plugins that reference each other.</summary>
    internal static void ValidateReferences(IMutableModel model)
    {
        foreach (var foreignKey in model.GetEntityTypes().SelectMany(type => type.GetDeclaredForeignKeys()))
        {
            var principal = foreignKey.PrincipalEntityType.PluginName();
            var dependent = foreignKey.DeclaringEntityType.PluginName();
            if (principal is not null && principal != dependent)
            {
                throw new InvalidOperationException(dependent is null
                    ? $"Platform entity {foreignKey.DeclaringEntityType.DisplayName()} can't reference {foreignKey.PrincipalEntityType.DisplayName()} from database model plugin '{principal}'."
                    : $"Database model plugin '{dependent}' can't reference {foreignKey.PrincipalEntityType.DisplayName()} from plugin '{principal}'.");
            }
        }
    }
}

public static class PluginEntityExtensions
{
    /// <summary>The plugin that added <paramref name="entityType"/>, or null for a platform entity.</summary>
    public static string? PluginName(this IReadOnlyEntityType entityType) =>
        entityType.FindAnnotation(DbModelPlugins.PluginAnnotation)?.Value as string;
}
