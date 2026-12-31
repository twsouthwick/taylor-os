using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class ImageHandleKeyConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<ImageHandleKeyRecord>
{
    internal const string Table = "image_handle_keys";
    internal const string PrimaryKey = "PK_image_handle_keys";

    public void Configure(EntityTypeBuilder<ImageHandleKeyRecord> entity)
    {
        entity.ToTable(Table);
        entity.HasKey(key => key.Id).HasName(PrimaryKey);
        entity.Property(key => key.Id).ValueGeneratedNever();
        entity.HasQueryFilter(_ => context.CurrentOwnerId == null);
        entity.Property(key => key.ProtectedKey).HasMaxLength(1024).IsRequired();
    }
}
