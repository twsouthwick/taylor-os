using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Home;

internal sealed class HomeEntityRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string AccountAlias { get; init; }
    public required string EntityId { get; init; }
    public required string Name { get; set; }
    public required string Domain { get; init; }
    public string? Room { get; set; }
    public string? Area { get; set; }
    public DateTimeOffset? AreaCheckedAt { get; set; }
    public HomeEntitySensitivity Sensitivity { get; init; }
    public DateTimeOffset AddedAt { get; init; }
    public HomeStateRow? State { get; set; }
}

/// <summary>An entity's latest reading. Each refresh overwrites it; no history is kept.</summary>
internal sealed class HomeStateRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string AccountAlias { get; init; }
    public required string EntityId { get; init; }
    public HomeReadingKind Kind { get; set; }
    public string? Value { get; set; }
    public string? Unit { get; set; }
    public DateTimeOffset? LastChanged { get; set; }
    public DateTimeOffset ReadAt { get; set; }
    public HomeSourceStatus Status { get; set; }
}

internal sealed class HomeModel : IDbModelBuilderPlugin
{
    public string Name => "home";
    public string Schema => "home";

    public void Configure(ModelBuilder modelBuilder)
    {
        var entities = modelBuilder.Entity<HomeEntityRow>();
        entities.ToTable("entities");
        entities.HasKey(row => new { row.OwnerId, row.AccountAlias, row.EntityId });
        entities.Property(row => row.EntityId).HasMaxLength(HomeLimits.MaxEntityIdLength).AsOrdinal();
        entities.Property(row => row.Name).HasMaxLength(HomeLimits.MaxNameLength);
        entities.Property(row => row.Domain).HasMaxLength(HomeLimits.MaxDomainLength).AsOrdinal();
        entities.Property(row => row.Room).HasMaxLength(HomeLimits.MaxRoomLength);
        entities.Property(row => row.Area).HasMaxLength(HomeLimits.MaxAreaLength);
        entities.HasOne<AccountConnection>().WithMany()
            .HasForeignKey(row => new { row.OwnerId, row.AccountAlias }).OnDelete(DeleteBehavior.Cascade);

        var states = modelBuilder.Entity<HomeStateRow>();
        states.ToTable("states");
        states.HasKey(row => new { row.OwnerId, row.AccountAlias, row.EntityId });
        states.Property(row => row.EntityId).HasMaxLength(HomeLimits.MaxEntityIdLength).AsOrdinal();
        states.Property(row => row.Value).HasMaxLength(HomeLimits.MaxValueLength);
        states.Property(row => row.Unit).HasMaxLength(HomeLimits.MaxUnitLength);
        states.HasOne<HomeEntityRow>().WithOne(row => row.State)
            .HasForeignKey<HomeStateRow>(row => new { row.OwnerId, row.AccountAlias, row.EntityId }).OnDelete(DeleteBehavior.Cascade);
    }
}
