using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

/// <summary>
/// A row that belongs to one owner. <see cref="TayOsDbContextBase"/> adds its named owner filter to every owned entity, sets
/// the owner on new rows and rejects writes to other owners' rows.
/// </summary>
public interface IOwnedEntity
{
    Guid OwnerId { get; }
}

/// <summary>
/// Adds entities to the shared database model. Register one with <c>AddDbModelPlugin&lt;TPlugin&gt;()</c>.
/// <see cref="TayOsDbContextBase"/> runs every registered plugin after the platform entities and excludes the entities it adds
/// from the platform migrations; the plugin migrates them itself through <see cref="PluginMigrationsDbContext{TPlugin}"/>.
/// </summary>
/// <remarks>
/// A plugin's entities may reference platform tables that <see cref="PlatformTables"/> maps, such as
/// <see cref="AccountConnection"/>. Platform entities never reference plugin entities, and plugins never reference each other.
/// Expose each entity as a C# extension property on <see cref="TayOsDbContextBase"/> for typed access.
/// </remarks>
public interface IDbModelBuilderPlugin
{
    /// <summary>A stable name. It names the plugin's migration history table and its database migration.</summary>
    string Name { get; }

    /// <summary>The schema for the plugin's tables and migration history, or null for the default schema.</summary>
    string? Schema => null;

    /// <summary>Names of other database migrations this plugin's migrations run after. The platform always runs first.</summary>
    IReadOnlyCollection<string> DependsOn => [];

    void Configure(ModelBuilder modelBuilder);
}
