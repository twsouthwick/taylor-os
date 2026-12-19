using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class DataProtectionKeyConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<DataProtectionKeyRecord>
{
    public void Configure(EntityTypeBuilder<DataProtectionKeyRecord> entity)
    {
        entity.ToTable("data_protection_keys");
        entity.HasKey(key => key.FriendlyName);
        entity.HasQueryFilter(_ => context.CurrentOwnerId == null);
        entity.Property(key => key.FriendlyName).HasMaxLength(256);
        entity.Property(key => key.Xml).IsRequired();
    }
}
