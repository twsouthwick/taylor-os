using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

// Data protection keys are shared by the app, so they have no owner query filter.
internal sealed class DataProtectionKeyConfiguration : IEntityTypeConfiguration<DataProtectionKeyRecord>
{
    public void Configure(EntityTypeBuilder<DataProtectionKeyRecord> entity)
    {
        entity.ToTable("data_protection_keys");
        entity.HasKey(key => key.FriendlyName);
        entity.Property(key => key.FriendlyName).HasMaxLength(256);
        entity.Property(key => key.Xml).IsRequired();
    }
}
