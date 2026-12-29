using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Traffic;

internal sealed class TrafficCameraRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public long Id { get; init; }
    public required string Source { get; init; }
    public required string CameraId { get; init; }
    public required string Name { get; init; }
    public bool ResumeRequired { get; set; }
}

internal sealed class TrafficPreferenceRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public bool NearbyResortCameras { get; set; }
}

internal sealed class TrafficModel : IDbModelBuilderPlugin
{
    public string Name => "traffic";
    public string Schema => "traffic";

    public void Configure(ModelBuilder modelBuilder)
    {
        var owner = PlatformTables.ReferenceEntityName(modelBuilder, PlatformTables.Owners);

        var cameras = modelBuilder.Entity<TrafficCameraRow>();
        cameras.ToTable("cameras");
        cameras.HasKey(camera => camera.Id);
        cameras.Property(camera => camera.Id).ValueGeneratedOnAdd();
        cameras.Property(camera => camera.Source).HasMaxLength(SavedTrafficCamera.MaxSourceLength).AsOrdinal();
        cameras.Property(camera => camera.CameraId).HasMaxLength(TrafficCameraListing.MaxIdLength).AsOrdinal();
        cameras.Property(camera => camera.Name).HasMaxLength(TrafficCameraListing.MaxNameLength);
        cameras.HasIndex(camera => new { camera.OwnerId, camera.Source, camera.CameraId }).IsUnique();
        cameras.HasOne(owner, null).WithMany().HasForeignKey(nameof(TrafficCameraRow.OwnerId)).OnDelete(DeleteBehavior.Cascade);

        var preferences = modelBuilder.Entity<TrafficPreferenceRow>();
        preferences.ToTable("preferences");
        preferences.HasKey(preference => preference.OwnerId);
        preferences.HasOne(owner, null).WithMany().HasForeignKey(nameof(TrafficPreferenceRow.OwnerId))
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal static class TrafficModelRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddTrafficModel() => builder.AddDbModelPlugin<TrafficModel>();
    }

    extension(TayOsDbContextBase db)
    {
        internal DbSet<TrafficCameraRow> TrafficCameras => db.Set<TrafficCameraRow>();
        internal DbSet<TrafficPreferenceRow> TrafficPreferences => db.Set<TrafficPreferenceRow>();
    }
}
