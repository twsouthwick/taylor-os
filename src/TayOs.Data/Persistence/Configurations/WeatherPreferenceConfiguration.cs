using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class WeatherPreferenceConfiguration : IEntityTypeConfiguration<WeatherPreferenceRecord>
{
    public void Configure(EntityTypeBuilder<WeatherPreferenceRecord> entity)
    {
        entity.ToTable("weather_preferences");
        entity.HasKey(preference => preference.OwnerId);
        entity.HasOne<OwnerRecord>().WithOne().HasForeignKey<WeatherPreferenceRecord>(preference => preference.OwnerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
