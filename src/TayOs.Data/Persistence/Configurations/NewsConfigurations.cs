using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class NewsSubscriptionConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<NewsSubscription>
{
    public void Configure(EntityTypeBuilder<NewsSubscription> entity)
    {
        entity.ToTable("news_subscriptions");
        entity.HasKey(feed => new { feed.OwnerId, feed.Id });
        entity.HasQueryFilter(feed => context.CurrentOwnerId == feed.OwnerId);
        entity.Property(feed => feed.FeedUrl).HasMaxLength(2048).UseCollation("C");
        entity.Property(feed => feed.Title).HasMaxLength(256);
        entity.Property(feed => feed.SiteUrl).HasMaxLength(2048);
        entity.Property(feed => feed.Group).HasMaxLength(256);
        entity.Property(feed => feed.ValidatorUrl).HasMaxLength(2048);
        entity.Property(feed => feed.DocumentHash).HasMaxLength(64);
        entity.Property(feed => feed.RefreshError).HasMaxLength(256);
        entity.Property(feed => feed.Version).IsRowVersion();
        entity.HasIndex(feed => new { feed.OwnerId, feed.FeedUrl }).IsUnique();
        entity.Property(feed => feed.OpmlEntryUrl).HasMaxLength(2048).UseCollation("C");
        // Unfollowing a list removes the feeds it added (and their credentials); saved digest entries are kept.
        entity.HasOne<NewsOpmlList>().WithMany().HasForeignKey(feed => new { feed.OwnerId, feed.OpmlListId })
            .IsRequired(false).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(feed => feed.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class NewsOpmlListConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<NewsOpmlList>
{
    public void Configure(EntityTypeBuilder<NewsOpmlList> entity)
    {
        entity.ToTable("news_opml_lists");
        entity.HasKey(list => new { list.OwnerId, list.Id });
        entity.HasQueryFilter(list => context.CurrentOwnerId == list.OwnerId);
        entity.Property(list => list.Url).HasMaxLength(2048).UseCollation("C");
        entity.Property(list => list.Title).HasMaxLength(256);
        entity.Property(list => list.ValidatorUrl).HasMaxLength(2048);
        entity.Property(list => list.DocumentHash).HasMaxLength(64);
        entity.Property(list => list.SyncError).HasMaxLength(256);
        entity.HasIndex(list => new { list.OwnerId, list.Url }).IsUnique();
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(list => list.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class NewsEntryConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<NewsEntry>
{
    public void Configure(EntityTypeBuilder<NewsEntry> entity)
    {
        entity.ToTable("news_entries");
        entity.HasKey(entry => new { entry.OwnerId, entry.SubscriptionId, entry.Key });
        entity.HasQueryFilter(entry => context.CurrentOwnerId == entry.OwnerId);
        entity.Property(entry => entry.Key).HasMaxLength(64);
        entity.Property(entry => entry.ContentHash).HasMaxLength(64);
        entity.Property(entry => entry.FeedTitle).HasMaxLength(256);
        entity.Property(entry => entry.Title).HasMaxLength(256);
        entity.Property(entry => entry.Url).HasMaxLength(2048);
        entity.Property(entry => entry.Excerpt).HasMaxLength(1024);
        entity.Property(entry => entry.ArticleReason).HasMaxLength(256);
        entity.Property(entry => entry.ArticleText).HasMaxLength(32768);
        entity.Property(entry => entry.ArticleTitle).HasMaxLength(256);
        entity.Property(entry => entry.ArticleAuthor).HasMaxLength(256);
        entity.Property(entry => entry.ArticleCredentialOrigin).HasMaxLength(2048).UseCollation("C");
        entity.Property(entry => entry.ArticlePublisherId).HasMaxLength(64).UseCollation("C");
        entity.HasIndex(entry => new { entry.OwnerId, entry.FirstSeenAtUtc }).IsDescending(false, true);
        entity.HasIndex(entry => new { entry.OwnerId, entry.FirstSeenAtUtc, entry.SubscriptionId, entry.Key })
            .IsDescending(false, true, false, false).HasFilter("\"ArticleText\" IS NOT NULL");
        entity.HasIndex(entry => new { entry.OwnerId, entry.SubscriptionId, entry.FirstSeenAtUtc, entry.Key })
            .HasFilter("\"ArticleStatus\" IS NULL OR \"ArticleRetryAtUtc\" IS NOT NULL");
        // Removing a subscription must not erase entries already saved in the digest.
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(entry => entry.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class NewsCredentialConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<NewsCredential>
{
    public void Configure(EntityTypeBuilder<NewsCredential> entity)
    {
        entity.ToTable("news_credentials");
        entity.HasKey(credential => new { credential.OwnerId, credential.SubscriptionId, credential.Use });
        entity.HasQueryFilter(credential => context.CurrentOwnerId == credential.OwnerId);
        entity.Property(credential => credential.Origin).HasMaxLength(2048).UseCollation("C");
        entity.HasOne<NewsSubscription>().WithMany()
            .HasForeignKey(credential => new { credential.OwnerId, credential.SubscriptionId })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class NewsPublisherSessionConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<NewsPublisherSession>
{
    public void Configure(EntityTypeBuilder<NewsPublisherSession> entity)
    {
        entity.ToTable("news_publisher_sessions");
        entity.HasKey(session => new { session.OwnerId, session.PublisherId });
        entity.HasQueryFilter(session => context.CurrentOwnerId == session.OwnerId);
        entity.Property(session => session.PublisherId).HasMaxLength(64).UseCollation("C");
        entity.Property(session => session.Origin).HasMaxLength(2048).UseCollation("C");
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(session => session.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class NewsPublisherConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<NewsPublisherRecord>
{
    public void Configure(EntityTypeBuilder<NewsPublisherRecord> entity)
    {
        entity.ToTable("news_publishers");
        entity.HasKey(publisher => new { publisher.OwnerId, publisher.PublisherId });
        entity.HasQueryFilter(publisher => context.CurrentOwnerId == publisher.OwnerId);
        entity.Property(publisher => publisher.PublisherId).HasMaxLength(64).UseCollation("C");
        entity.Property(publisher => publisher.Name).HasMaxLength(128);
        entity.Property(publisher => publisher.Origin).HasMaxLength(2048).UseCollation("C");
        entity.Property(publisher => publisher.SignInUrl).HasMaxLength(2048);
        entity.HasIndex(publisher => new { publisher.OwnerId, publisher.Origin }).IsUnique();
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(publisher => publisher.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class NewsPreferenceConfiguration(TayOsDbContext context) : IEntityTypeConfiguration<NewsPreferenceRecord>
{
    public void Configure(EntityTypeBuilder<NewsPreferenceRecord> entity)
    {
        entity.ToTable("news_preferences");
        entity.HasKey(preference => new { preference.OwnerId, preference.Kind, preference.Value });
        entity.HasQueryFilter(preference => context.CurrentOwnerId == preference.OwnerId);
        entity.Property(preference => preference.Value).HasMaxLength(TayOs.Models.NewsPreferences.MaxSourceLength).UseCollation("C");
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(preference => preference.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}
