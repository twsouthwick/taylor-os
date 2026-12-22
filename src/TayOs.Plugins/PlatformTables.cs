using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

/// <summary>The platform tables plugin entities may reference, and the keys their foreign keys point at.</summary>
public static class PlatformTables
{
    public const string Owners = "owners";
    public const string AccountConnections = "account_connections";

    public static string ReferenceEntityName(ModelBuilder modelBuilder, string table) =>
        modelBuilder.Model.GetEntityTypes().Single(entity => entity.GetTableName() == table && entity.GetSchema() is null).Name;

    /// <summary>Maps the referenceable platform tables. Both the platform context and plugin migrations use this mapping.</summary>
    internal static void Map(ModelBuilder modelBuilder)
    {
        var connection = modelBuilder.Entity<AccountConnection>();
        connection.ToTable(AccountConnections);
        connection.HasKey(a => new { a.OwnerId, a.Alias });
        connection.Property(a => a.Alias).HasMaxLength(64);
    }

    internal static void MapForPluginMigrations(ModelBuilder modelBuilder)
    {
        Map(modelBuilder);
        var owners = modelBuilder.SharedTypeEntity<Dictionary<string, object>>(Owners);
        owners.ToTable(Owners, mapping => mapping.ExcludeFromMigrations());
        owners.IndexerProperty<Guid>("Id");
        owners.HasKey("Id");
    }
}
