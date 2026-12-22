namespace TayOs.News;

/// <summary>
/// The news module's tables, in the <c>news</c> schema. Every row belongs to an owner and is removed with them; saved
/// stories are kept when their feed is removed, because digests are historical snapshots.
/// </summary>
internal sealed class NewsModel : IDbModelBuilderPlugin
{
    internal const string SchemaName = "news";
    internal const string SubscriptionsTable = "subscriptions";
    internal const string OpmlListsTable = "opml_lists";

    public string Name => "news";
    public string Schema => SchemaName;

    public void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(new NewsOpmlListConfiguration());
        modelBuilder.ApplyConfiguration(new NewsSubscriptionConfiguration());
        modelBuilder.ApplyConfiguration(new NewsEntryConfiguration());
        modelBuilder.ApplyConfiguration(new NewsCredentialConfiguration());
        modelBuilder.ApplyConfiguration(new NewsPublisherConfiguration());
        modelBuilder.ApplyConfiguration(new NewsPreferenceConfiguration());

        var owners = PlatformTables.ReferenceEntityName(modelBuilder, PlatformTables.Owners);
        modelBuilder.Entity<NewsSubscription>().HasOne(owners, null).WithMany()
            .HasForeignKey(nameof(NewsSubscription.OwnerId)).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<NewsOpmlList>().HasOne(owners, null).WithMany()
            .HasForeignKey(nameof(NewsOpmlList.OwnerId)).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<NewsEntry>().HasOne(owners, null).WithMany()
            .HasForeignKey(nameof(NewsEntry.OwnerId)).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<NewsPublisherRecord>().HasOne(owners, null).WithMany()
            .HasForeignKey(nameof(NewsPublisherRecord.OwnerId)).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<NewsPreferenceRecord>().HasOne(owners, null).WithMany()
            .HasForeignKey(nameof(NewsPreferenceRecord.OwnerId)).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class NewsModelDesignFactory : PluginMigrationsDesignFactory<NewsModel>
{
    protected override void ConfigureProvider(DbContextOptionsBuilder options) =>
        options.UseNpgsql("Host=127.0.0.1;Database=taylordb");
}

internal static class NewsModelRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddNewsModel() => builder.AddDbModelPlugin<NewsModel>();
    }

    extension(TayOsDbContextBase db)
    {
        internal Guid RequiredOwnerId => db.CurrentOwnerId
            ?? throw new UnauthorizedAccessException("A Taylor OS user context is required.");

        internal Task LockUserAsync(CancellationToken ct) => db.LockOwnerAsync(ct);

        internal DbSet<NewsSubscription> NewsSubscriptions => db.Set<NewsSubscription>();
        internal DbSet<NewsOpmlList> NewsOpmlLists => db.Set<NewsOpmlList>();
        internal DbSet<NewsEntry> NewsEntries => db.Set<NewsEntry>();
        internal DbSet<NewsCredential> NewsCredentials => db.Set<NewsCredential>();
        internal DbSet<NewsPublisherRecord> NewsPublishers => db.Set<NewsPublisherRecord>();
        internal DbSet<NewsPreferenceRecord> NewsPreferences => db.Set<NewsPreferenceRecord>();
    }

    extension(IUserDbContextFactory contexts)
    {
        /// <summary>Opens the current owner's context in a transaction that holds the owner lock.</summary>
        internal async Task<OwnerLockedDb> CreateOwnerLockedAsync(CancellationToken ct)
        {
            var db = await contexts.CreateDbContextAsync(ct);
            try
            {
                var transaction = await db.Database.BeginTransactionAsync(ct);
                try
                {
                    await db.LockOwnerAsync(ct);
                    return new(db, transaction);
                }
                catch
                {
                    await transaction.DisposeAsync();
                    throw;
                }
            }
            catch
            {
                await db.DisposeAsync();
                throw;
            }
        }
    }
}

/// <summary>An owner context in a transaction holding the owner lock. Dispose it; commit to keep its writes.</summary>
internal sealed class OwnerLockedDb(TayOsDbContextBase db, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    : IAsyncDisposable
{
    public TayOsDbContextBase Db => db;

    public Task CommitAsync(CancellationToken ct) => transaction.CommitAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await transaction.DisposeAsync();
        await db.DisposeAsync();
    }
}

/// <summary>Drops feed providers' saved state for removed sources, in the caller's transaction.</summary>
internal static class NewsFeedState
{
    internal static async Task RemoveAsync(TayOsDbContextBase db, IEnumerable<IDbFeedStateCleanup>? cleanups,
        IReadOnlyCollection<Guid> sourceIds, CancellationToken ct)
    {
        if (sourceIds.Count == 0)
        {
            return;
        }
        foreach (var cleanup in cleanups ?? [])
        {
            await cleanup.RemoveAsync(db, sourceIds, ct);
        }
    }
}
