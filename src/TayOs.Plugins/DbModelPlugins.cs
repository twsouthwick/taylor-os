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

    /// <summary>Runs <paramref name="plugin"/> and marks the entity types it added as its own, in its schema.</summary>
    internal static void Apply(ModelBuilder modelBuilder, IDbModelBuilderPlugin plugin)
    {
        if (string.IsNullOrWhiteSpace(plugin.Name))
        {
            throw new InvalidOperationException($"Database model plugin {plugin.GetType().Name} needs a name.");
        }

        var existing = modelBuilder.Model.GetEntityTypes().ToHashSet();
        plugin.Configure(modelBuilder);
        foreach (var entityType in modelBuilder.Model.GetEntityTypes().Where(type => !existing.Contains(type)))
        {
            entityType.SetAnnotation(PluginAnnotation, plugin.Name);
            if (plugin.Schema is { } schema && entityType.BaseType is null && !entityType.IsOwned() && entityType.GetSchema() is null)
            {
                entityType.SetSchema(schema);
            }
        }
    }

    /// <summary>The plugin that added <paramref name="entityType"/>, or null for a platform entity.</summary>
    public static string? PluginName(this IReadOnlyEntityType entityType) => entityType.FindAnnotation(PluginAnnotation)?.Value as string;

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
