using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TayOs.Pages;

namespace TayOs.Data;

internal sealed class OwnerRecordConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<OwnerRecord>
{
    public void Configure(EntityTypeBuilder<OwnerRecord> entity)
    {
        entity.ToTable("owners");
        entity.HasKey(owner => owner.Id);
        entity.HasQueryFilter(owner => context.CurrentOwnerId == owner.Id);
        entity.WithRowVersion();
    }
}

internal sealed class AppUserConfiguration : IEntityTypeConfiguration<AppUser>
{
    public void Configure(EntityTypeBuilder<AppUser> entity)
    {
        entity.ToTable("app_users");
        entity.HasKey(user => user.OwnerId);
        entity.Property(user => user.Issuer).HasMaxLength(512).AsOrdinal();
        entity.Property(user => user.Subject).HasMaxLength(255).AsOrdinal();
        entity.Property(user => user.Email).HasMaxLength(320);
        entity.HasIndex(user => new { user.Issuer, user.Subject }).IsUnique().HasDatabaseName(TayOsDbContext.AppUserIdentityIndex);
        entity.HasOne<OwnerRecord>()
            .WithOne()
            .HasForeignKey<AppUser>(user => user.OwnerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ProviderOptInConfiguration : IEntityTypeConfiguration<ProviderOptIn>
{
    public void Configure(EntityTypeBuilder<ProviderOptIn> entity)
    {
        entity.ToTable("provider_opt_ins");
        entity.HasKey(choice => new { choice.OwnerId, choice.ProviderId });
        entity.Property(choice => choice.ProviderId).HasMaxLength(64).AsOrdinal();
        entity.HasOne<OwnerRecord>()
            .WithMany()
            .HasForeignKey(choice => choice.OwnerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class DashboardPreferenceConfiguration : IEntityTypeConfiguration<DashboardPreference>
{
    public void Configure(EntityTypeBuilder<DashboardPreference> entity)
    {
        entity.ToTable("dashboard_preferences");
        entity.HasKey(preference => preference.OwnerId);
        entity.Property(preference => preference.DesignStyle).HasMaxLength(TayOs.Services.DesignStyleCatalog.MaxIdLength).AsOrdinal();
        entity.Property(preference => preference.Theme).HasMaxLength(TayOs.Services.DashboardTheme.MaxIdLength).AsOrdinal();
        entity.Property(preference => preference.DisplayTimeZone).HasMaxLength(TayOs.Services.DisplayPreferences.MaxTimeZoneIdLength).AsOrdinal();
        entity.HasOne<OwnerRecord>()
            .WithOne()
            .HasForeignKey<DashboardPreference>(preference => preference.OwnerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class PageLayoutConfiguration : IEntityTypeConfiguration<PageLayoutRecord>
{
    public void Configure(EntityTypeBuilder<PageLayoutRecord> entity)
    {
        entity.ToTable("page_layouts");
        entity.HasKey(layout => new { layout.OwnerId, layout.PageId });
        entity.Property(layout => layout.PageId).HasMaxLength(TayOs.Pages.PageLayout.MaxPageIdLength).AsOrdinal();
        entity.Property(layout => layout.Layout).AsJson();
        entity.HasOne<OwnerRecord>()
            .WithMany()
            .HasForeignKey(layout => layout.OwnerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class CustomPageConfiguration : IEntityTypeConfiguration<CustomPageRecord>
{
    public void Configure(EntityTypeBuilder<CustomPageRecord> entity)
    {
        entity.ToTable("custom_pages");
        entity.HasKey(page => new { page.OwnerId, page.Id });
        entity.Property(page => page.Id).HasMaxLength(PageLayout.MaxPageIdLength).AsOrdinal();
        entity.Property(page => page.Title).HasMaxLength(IUserPages.MaxTitleLength);
        entity.Property(page => page.IconId).HasMaxLength(PageIcons.MaxIdLength).AsOrdinal();
        entity.Property(page => page.LayoutStyleId).HasMaxLength(PageLayoutStyles.MaxIdLength).AsOrdinal();
        entity.Property(page => page.TemplateId).HasMaxLength(PageLayout.MaxPageIdLength).AsOrdinal();
        entity.HasOne<OwnerRecord>()
            .WithMany()
            .HasForeignKey(page => page.OwnerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class CustomPageSeedConfiguration : IEntityTypeConfiguration<CustomPageSeedRecord>
{
    public void Configure(EntityTypeBuilder<CustomPageSeedRecord> entity)
    {
        entity.ToTable("custom_page_seeds");
        entity.HasKey(seed => seed.OwnerId);
        entity.HasOne<OwnerRecord>()
            .WithOne()
            .HasForeignKey<CustomPageSeedRecord>(seed => seed.OwnerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
