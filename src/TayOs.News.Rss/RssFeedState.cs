using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Feeds;

namespace TayOs.News.Rss;

internal sealed class RssFeedState : IOwnedEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OwnerId { get; set; }
    public Guid? SubscriptionId { get; init; }
    public Guid? OpmlListId { get; init; }
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public required string ValidatorUrl { get; set; }
    public required string DocumentHash { get; set; }
    public Guid CredentialRevision { get; set; }
}

internal static class RssFeedStateSets
{
    extension(TayOsDbContextBase db)
    {
        internal DbSet<RssFeedState> RssFeedStates => db.Set<RssFeedState>();
    }
}

internal sealed class RssFeedStateModel : IDbModelBuilderPlugin
{
    public string Name => "rss";
    public string? Schema => "rss";

    public void Configure(ModelBuilder modelBuilder)
    {
        var state = modelBuilder.Entity<RssFeedState>();
        state.ToTable("rss_feed_state", table => table.HasCheckConstraint("ck_rss_feed_state_one_source",
            """("SubscriptionId" IS NULL) <> ("OpmlListId" IS NULL)"""));
        state.HasKey(row => row.Id);
        state.Property(row => row.ValidatorUrl).HasMaxLength(2048);
        state.Property(row => row.DocumentHash).HasMaxLength(64);
        state.HasIndex(row => new { row.OwnerId, row.SubscriptionId }).IsUnique();
        state.HasIndex(row => new { row.OwnerId, row.OpmlListId }).IsUnique();
        state.HasOne(PlatformTables.ReferenceEntityName(modelBuilder, PlatformTables.NewsSubscriptions), null).WithMany()
            .HasForeignKey(nameof(RssFeedState.OwnerId), nameof(RssFeedState.SubscriptionId)).OnDelete(DeleteBehavior.Cascade);
        state.HasOne(PlatformTables.ReferenceEntityName(modelBuilder, PlatformTables.NewsOpmlLists), null).WithMany()
            .HasForeignKey(nameof(RssFeedState.OwnerId), nameof(RssFeedState.OpmlListId)).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class RssFeedStateDesignFactory : PluginMigrationsDesignFactory<RssFeedStateModel>
{
    protected override void ConfigureProvider(DbContextOptionsBuilder options) =>
        options.UseNpgsql("Host=127.0.0.1;Database=taylordb");
}

internal sealed record RssFeedStateUpdate(Guid OwnerId, Guid SourceId, FeedSourceKind Kind, Guid CredentialRevision,
    FeedValidators Validators, string DocumentHash) : IDbFeedStateUpdate
{
    internal static IQueryable<RssFeedState> ForSource(TayOsDbContextBase db, Guid id, FeedSourceKind kind) =>
        kind == FeedSourceKind.Opml
            ? db.RssFeedStates.Where(row => row.OpmlListId == id)
            : db.RssFeedStates.Where(row => row.SubscriptionId == id);

    public async Task ApplyAsync(TayOsDbContextBase db, bool complete, CancellationToken ct)
    {
        if (db.CurrentOwnerId != OwnerId || db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("RSS state updates require the source owner's transaction.");
        }

        var state = await ForSource(db, SourceId, Kind).SingleOrDefaultAsync(ct);
        if (!complete)
        {
            if (state is not null)
            {
                db.RssFeedStates.Remove(state);
            }
            return;
        }

        if (state is null)
        {
            state = new RssFeedState
            {
                SubscriptionId = Kind == FeedSourceKind.Feed ? SourceId : null,
                OpmlListId = Kind == FeedSourceKind.Opml ? SourceId : null,
                ValidatorUrl = Validators.Url,
                DocumentHash = DocumentHash
            };
            db.RssFeedStates.Add(state);
        }

        state.ValidatorUrl = Validators.Url;
        state.ETag = Validators.ETag;
        state.LastModified = Validators.LastModified;
        state.DocumentHash = DocumentHash;
        state.CredentialRevision = CredentialRevision;
    }
}
