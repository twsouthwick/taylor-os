using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TayOs.Models;

namespace TayOs.Data;

internal sealed class WeatherPlaceConfiguration : IEntityTypeConfiguration<WeatherPlaceRecord>
{
    public void Configure(EntityTypeBuilder<WeatherPlaceRecord> entity)
    {
        entity.ToTable("weather_places");
        entity.HasKey(place => new { place.OwnerId, place.Id });
        entity.Property(place => place.City).HasMaxLength(WeatherLocation.MaxNameLength);
        entity.Property(place => place.Region).HasMaxLength(WeatherLocation.MaxNameLength);
        entity.Property(place => place.Country).HasMaxLength(WeatherLocation.MaxNameLength);
        entity.Property(place => place.Label).HasMaxLength(SavedWeatherPlace.MaxLabelLength);
        entity.HasIndex(place => place.OwnerId).IsUnique().HasFilter("\"IsDefault\"");
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(place => place.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}
