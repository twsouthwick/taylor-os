using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Weather;

internal sealed class WeatherPlaceRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public long Id { get; init; }
    public required string City { get; init; }
    public string? Region { get; init; }
    public string? Country { get; init; }
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public string? Label { get; set; }
    public bool IsDefault { get; set; }
}

internal sealed class WeatherPreferenceRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public TemperatureUnit Unit { get; set; }
}

internal sealed class WeatherModel : IDbModelBuilderPlugin
{
    public string Name => "weather";
    public string Schema => "weather";

    public void Configure(ModelBuilder modelBuilder)
    {
        var owner = PlatformTables.ReferenceEntityName(modelBuilder, PlatformTables.Owners);

        var places = modelBuilder.Entity<WeatherPlaceRow>();
        places.ToTable("places");
        places.HasKey(place => new { place.OwnerId, place.Id });
        places.Property(place => place.City).HasMaxLength(WeatherLocation.MaxNameLength);
        places.Property(place => place.Region).HasMaxLength(WeatherLocation.MaxNameLength);
        places.Property(place => place.Country).HasMaxLength(WeatherLocation.MaxNameLength);
        places.Property(place => place.Label).HasMaxLength(SavedWeatherPlace.MaxLabelLength);
        places.HasIndex(place => place.OwnerId).IsUnique().HasFilter("\"IsDefault\"");
        places.HasOne(owner, null).WithMany().HasForeignKey(nameof(WeatherPlaceRow.OwnerId)).OnDelete(DeleteBehavior.Cascade);

        var preferences = modelBuilder.Entity<WeatherPreferenceRow>();
        preferences.ToTable("preferences");
        preferences.HasKey(preference => preference.OwnerId);
        preferences.HasOne(owner, null).WithMany().HasForeignKey(nameof(WeatherPreferenceRow.OwnerId))
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class WeatherModelDesignFactory : PluginMigrationsDesignFactory<WeatherModel>
{
    protected override void ConfigureProvider(DbContextOptionsBuilder options) =>
        options.UseNpgsql("Host=127.0.0.1;Database=taylordb");
}

internal static class WeatherModelRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddWeatherModel() => builder.AddDbModelPlugin<WeatherModel>();
    }

    extension(TayOsDbContextBase db)
    {
        internal DbSet<WeatherPlaceRow> WeatherPlaces => db.Set<WeatherPlaceRow>();
        internal DbSet<WeatherPreferenceRow> WeatherPreferences => db.Set<WeatherPreferenceRow>();
    }
}
