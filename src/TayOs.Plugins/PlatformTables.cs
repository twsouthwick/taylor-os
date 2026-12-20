using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

/// <summary>The platform tables plugin entities may reference, and the keys their foreign keys point at.</summary>
public static class PlatformTables
{
    public const string Owners = "owners";
    public const string AccountConnections = "account_connections";
    public const string NewsSubscriptions = "news_subscriptions";
    public const string NewsOpmlLists = "news_opml_lists";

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
        MapOwnerKey(NewsSubscriptions);
        MapOwnerKey(NewsOpmlLists);

        void MapOwnerKey(string table)
        {
            // Only the principal keys are needed here. The shared runtime model uses Data's actual entities.
            var entity = modelBuilder.SharedTypeEntity<Dictionary<string, object>>(table);
            entity.ToTable(table, mapping => mapping.ExcludeFromMigrations());
            entity.IndexerProperty<Guid>("OwnerId");
            entity.IndexerProperty<Guid>("Id");
            entity.HasKey("OwnerId", "Id");
        }
    }
}
