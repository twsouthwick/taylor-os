using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Mountains;

internal sealed class SkiResortRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public long Id { get; init; }
    public required string Name { get; set; }
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public double? Elevation { get; init; }
    public string? Link { get; init; }
}

internal sealed class MountainsModel : IDbModelBuilderPlugin
{
    public string Name => "mountains";
    public string Schema => "mountains";

    public void Configure(ModelBuilder modelBuilder)
    {
        var owner = PlatformTables.ReferenceEntityName(modelBuilder, PlatformTables.Owners);

        var resorts = modelBuilder.Entity<SkiResortRow>();
        resorts.ToTable("resorts");
        resorts.HasKey(resort => resort.Id);
        resorts.Property(resort => resort.Id).ValueGeneratedOnAdd();
        resorts.Property(resort => resort.Name).HasMaxLength(SkiResortRules.MaxNameLength);
        resorts.Property(resort => resort.Link).HasMaxLength(SkiResortRules.MaxLinkLength).AsOrdinal();
        resorts.HasIndex(resort => resort.OwnerId);
        resorts.HasOne(owner, null).WithMany().HasForeignKey(nameof(SkiResortRow.OwnerId)).OnDelete(DeleteBehavior.Cascade);
    }
}

internal static class MountainsModelRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMountainsModel() => builder.AddDbModelPlugin<MountainsModel>();
    }

    extension(TayOsDbContextBase db)
    {
        internal DbSet<SkiResortRow> SkiResorts => db.Set<SkiResortRow>();
    }
}
