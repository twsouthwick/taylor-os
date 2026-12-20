using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class OwnerRecordConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<OwnerRecord>
{
    public void Configure(EntityTypeBuilder<OwnerRecord> entity)
    {
        entity.ToTable("owners");
        entity.HasKey(owner => owner.Id);
        entity.HasQueryFilter(owner => context.CurrentOwnerId == owner.Id);
        entity.Property<uint>("xmin").IsRowVersion();
        entity.Property(owner => owner.AgentInferenceConsent);
    }
}

internal sealed class AppUserConfiguration : IEntityTypeConfiguration<AppUser>
{
    public void Configure(EntityTypeBuilder<AppUser> entity)
    {
        entity.ToTable("app_users");
        entity.HasKey(user => user.OwnerId);
        entity.Property(user => user.Issuer).HasMaxLength(512).UseCollation("C");
        entity.Property(user => user.Subject).HasMaxLength(255).UseCollation("C");
        entity.Property(user => user.Email).HasMaxLength(320);
        entity.HasIndex(user => new { user.Issuer, user.Subject }).IsUnique().HasDatabaseName(TayOsDbContext.AppUserIdentityIndex);
        entity.HasOne<OwnerRecord>()
            .WithOne()
            .HasForeignKey<AppUser>(user => user.OwnerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
