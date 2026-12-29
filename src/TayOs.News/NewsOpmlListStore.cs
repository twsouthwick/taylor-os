
namespace TayOs.News;

internal sealed record NewsOpmlSyncState(IReadOnlySet<string> EntryUrls, IReadOnlySet<string> FollowedUrls,
    IReadOnlySet<string> MemberFeedUrls);

/// <summary>A feed the list names that isn't followed yet, validated and ready to add.</summary>
internal sealed record NewsOpmlAddition(string EntryUrl, ValidatedFeed Feed, string? Group);

/// <summary>
/// The outcome of reading a followed list. <see cref="EntryUrls"/> is every usable URL the list names; feeds the
/// list added earlier and no longer names are unfollowed. <see cref="Pending"/> counts entries that couldn't be
/// checked this time; they're retried next refresh and never cause a removal.
/// </summary>
internal sealed record NewsOpmlSyncResult(IFeedStateUpdate? StateUpdate, string? Title,
    IReadOnlyCollection<string> EntryUrls, IReadOnlyCollection<NewsOpmlAddition> Additions, int Pending,
    bool Reconcile = true)
{
    internal static NewsOpmlSyncResult Unchanged(IFeedStateUpdate? update) =>
        new(update, null, [], [], 0, Reconcile: false);
}

internal interface INewsOpmlSyncStore
{
    Task<bool> IsActiveAsync(Guid id, CancellationToken ct);
    Task<NewsOpmlSyncState?> ReadForSyncAsync(Guid id, CancellationToken ct);
    Task<Guid[]> FailAsync(JobLease lease, Guid id, string error, CancellationToken ct);
    Task<Guid[]> SaveAsync(JobLease lease, Guid id, NewsOpmlSyncResult result, CancellationToken ct);
}

internal sealed class NewsOpmlListStore(IUserData contexts, TimeProvider time,
    IOwnerChangePublisher? changes = null, IJobStateStore? jobs = null, IEnumerable<IDbFeedStateCleanup>? feedState = null)
    : INewsOpmlSyncStore
{
    public Task<IReadOnlyList<NewsOpmlListView>> ListAsync(CancellationToken ct = default) =>
        WithDatabaseAsync<IReadOnlyList<NewsOpmlListView>>(ct, async db => await db.NewsOpmlLists.AsNoTracking()
            .OrderBy(list => list.Title).ThenBy(list => list.Id)
            .Select(list => new NewsOpmlListView(list.Id, list.Url, list.Title, list.LastSuccessfulSyncAtUtc, list.SyncError)
                { ResumeRequired = list.ResumeRequired })
            .ToListAsync(ct));

    public Task<bool> AnyAsync(CancellationToken ct) => WithDatabaseAsync(ct, db => db.NewsOpmlLists.AnyAsync(ct));

    public Task<bool> ExistsAsync(string url, CancellationToken ct) =>
        WithDatabaseAsync(ct, db => db.NewsOpmlLists.AnyAsync(list => list.Url == url, ct));

    public Task<bool> IsActiveAsync(Guid id, CancellationToken ct) =>
        WithJobDatabaseAsync(ct, db => db.NewsOpmlLists.AnyAsync(list => list.Id == id && !list.ResumeRequired, ct));

    public Task<bool> ResumeAsync(Guid id, CancellationToken ct) => WithDatabaseAsync(ct, async db =>
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        if (await db.NewsOpmlLists.Where(list => list.Id == id && list.ResumeRequired)
            .ExecuteUpdateAsync(setters => setters.SetProperty(list => list.ResumeRequired, false), ct) != 1)
            return false;
        await tx.CommitAsync(ct);
        changes?.Publish(db.RequiredOwnerId, ChangeTopic.FeedSources);
        return true;
    });

    public Task<bool> InsertAsync(string url, string title, CancellationToken ct) => WithDatabaseAsync(ct, async db =>
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        if (await db.NewsOpmlLists.AnyAsync(list => list.Url == url, ct))
        {
            return false;
        }
        db.NewsOpmlLists.Add(new NewsOpmlList { Url = url, Title = title });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        changes?.Publish(db.RequiredOwnerId, ChangeTopic.FeedSources);
        return true;
    });

    /// <summary>Unfollows the list. The database removes the feeds it added; saved digest entries are kept.</summary>
    public Task<bool> RemoveAsync(Guid id, CancellationToken ct = default) => WithDatabaseAsync(ct, async db =>
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        var feeds = await db.NewsSubscriptions.Where(feed => feed.OpmlListId == id).Select(feed => feed.Id).ToListAsync(ct);
        if (await db.NewsOpmlLists.Where(list => list.Id == id).ExecuteDeleteAsync(ct) != 1)
        {
            return false;
        }
        await NewsFeedState.RemoveAsync(db, feedState, [id, .. feeds], ct);
        await tx.CommitAsync(ct);
        changes?.Publish(db.RequiredOwnerId, ChangeTopic.FeedSources);
        return true;
    });

    public Task<NewsOpmlSyncState?> ReadForSyncAsync(Guid id, CancellationToken ct) => WithJobDatabaseAsync(ct, async db =>
    {
        if (!await db.NewsOpmlLists.AnyAsync(item => item.Id == id && !item.ResumeRequired, ct))
        {
            return null;
        }
        var entries = await db.NewsSubscriptions.Where(feed => feed.OpmlListId == id && feed.OpmlEntryUrl != null)
            .Select(feed => feed.OpmlEntryUrl!).ToListAsync(ct);
        return new NewsOpmlSyncState(entries.ToHashSet(StringComparer.Ordinal),
            await db.NewsSubscriptions.Select(feed => feed.FeedUrl).ToHashSetAsync(StringComparer.Ordinal, ct),
            await db.NewsSubscriptions.Where(feed => feed.OpmlListId == id).Select(feed => feed.FeedUrl)
                .ToHashSetAsync(StringComparer.Ordinal, ct));
    });

    /// <summary>Returns every subscription ID the list follows after a successful read, or none when it's gone or failed.</summary>
    public Task<Guid[]> FailAsync(JobLease lease, Guid id, string error, CancellationToken ct) =>
        SaveAsync(lease, id, null, error, ct);

    /// <inheritdoc cref="FailAsync"/>
    public Task<Guid[]> SaveAsync(JobLease lease, Guid id, NewsOpmlSyncResult result, CancellationToken ct) =>
        SaveAsync(lease, id, result, null, ct);

    private Task<Guid[]> SaveAsync(JobLease lease, Guid id, NewsOpmlSyncResult? result, string? error, CancellationToken ct) =>
        WithJobDatabaseAsync(ct, async db =>
    {
        if (db.CurrentOwnerId != lease.OwnerId)
            throw new UnauthorizedAccessException("A job lease can only be used by its own user.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        var list = await db.RowLocks.FindForUpdateAsync<NewsOpmlList, Guid>(db, id, ct);
        if (list is null || list.ResumeRequired)
        {
            return [];
        }
        if (jobs is null || await jobs.LockLeaseAsync(db, lease, ct) != JobLeaseState.Held)
        {
            throw new OperationCanceledException("The news refresh was cancelled or lost its lease.", ct);
        }

        if (result is null)
        {
            list.SyncError = error;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return [];
        }

        if (result.Reconcile)
        {
            var named = result.EntryUrls.ToHashSet(StringComparer.Ordinal);
            var entryUrls = named.ToArray();
            var urls = result.Additions.Select(addition => addition.Feed.Url).ToArray();
            var members = await db.NewsSubscriptions.Where(feed => feed.OpmlListId == id && urls.Contains(feed.FeedUrl))
                .Select(feed => new { feed.Id, feed.FeedUrl, feed.OpmlEntryUrl }).ToListAsync(ct);
            foreach (var addition in result.Additions)
            {
                if (named.Contains(addition.EntryUrl)
                    && members.FirstOrDefault(feed => feed.FeedUrl == addition.Feed.Url) is { } member
                    && !string.Equals(member.OpmlEntryUrl, addition.EntryUrl, StringComparison.Ordinal))
                {
                    // A listed URL may now permanently redirect to a feed this list already owns. Keep that
                    // subscription (and its credentials and edits) while moving its source URL to the new entry.
                    await db.NewsSubscriptions.Where(feed => feed.Id == member.Id)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(feed => feed.OpmlEntryUrl, addition.EntryUrl), ct);
                }
            }

            if (result.Pending == 0)
            {
                // A set-based delete, so a concurrent rename of a dropped feed can't fail the refresh.
                var dropped = db.NewsSubscriptions.Where(feed => feed.OpmlListId == id
                    && (feed.OpmlEntryUrl == null || !entryUrls.Contains(feed.OpmlEntryUrl)));
                var droppedIds = await dropped.Select(feed => feed.Id).ToListAsync(ct);
                await dropped.ExecuteDeleteAsync(ct);
                await NewsFeedState.RemoveAsync(db, feedState, droppedIds, ct);
            }

            var claimed = await db.NewsSubscriptions.Where(feed => feed.OpmlListId == id && feed.OpmlEntryUrl != null)
                .Select(feed => feed.OpmlEntryUrl!).ToHashSetAsync(StringComparer.Ordinal, ct);
            var followed = await db.NewsSubscriptions.Where(feed => urls.Contains(feed.FeedUrl)).Select(feed => feed.FeedUrl)
                .ToHashSetAsync(StringComparer.Ordinal, ct);
            // Feeds already followed directly or by another list, stay as they are and aren't claimed by this list.
            foreach (var addition in result.Additions)
            {
                if (named.Contains(addition.EntryUrl) && claimed.Add(addition.EntryUrl) && followed.Add(addition.Feed.Url))
                {
                    db.NewsSubscriptions.Add(new NewsSubscription
                    {
                        FeedUrl = addition.Feed.Url,
                        Title = addition.Feed.Metadata.Title,
                        SiteUrl = addition.Feed.Metadata.SiteUrl,
                        Group = addition.Group,
                        OpmlListId = id,
                        OpmlEntryUrl = addition.EntryUrl
                    });
                }
            }

            list.Title = result.Title ?? list.Title;
        }

        // Keep validators only for a complete read, so pending entries are retried even if the list is unchanged.
        var complete = result.Pending == 0;
        await db.ApplyFeedStateAsync(result.StateUpdate, complete, ct);
        list.SyncError = complete ? null : result.Pending == 1
            ? "One listed feed couldn't be checked. It will be retried on the next refresh."
            : $"{result.Pending} listed feeds couldn't be checked. They will be retried on the next refresh.";
        list.LastSuccessfulSyncAtUtc = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (result.Reconcile)
        {
            changes?.Publish(lease.OwnerId, ChangeTopic.FeedSources);
        }
        return await db.NewsSubscriptions.Where(feed => feed.OpmlListId == id).OrderBy(feed => feed.Id)
            .Select(feed => feed.Id).ToArrayAsync(ct);
    });

    // Refresh jobs classify raw database failures themselves, so they're not translated here.
    private async Task<T> WithJobDatabaseAsync<T>(CancellationToken ct, Func<TayOsDbContextBase, Task<T>> operation)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await operation(db);
    }

    private Task<T> WithDatabaseAsync<T>(CancellationToken ct, Func<TayOsDbContextBase, Task<T>> operation) =>
        PersistenceAccessException.TranslateAsync(async () =>
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await operation(db);
    });
}
