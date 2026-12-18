using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services.News;

internal sealed record NewsOpmlSyncState(string Url, string Title, string? ValidatorUrl, string? ETag,
    DateTimeOffset? LastModified, string? DocumentHash, IReadOnlySet<string> EntryUrls, IReadOnlySet<string> FollowedUrls,
    IReadOnlySet<string> MemberFeedUrls);

/// <summary>A feed the list names that isn't followed yet, validated and ready to add.</summary>
internal sealed record NewsOpmlAddition(string EntryUrl, ValidatedFeed Feed, string? Group);

/// <summary>
/// The outcome of reading a followed list. <see cref="EntryUrls"/> is every usable URL the list names; feeds the
/// list added earlier and no longer names are unfollowed. <see cref="Pending"/> counts entries that couldn't be
/// checked this time; they're retried next refresh and never cause a removal.
/// </summary>
internal sealed record NewsOpmlSyncResult(FeedValidators? Validators, string? DocumentHash, string? Title,
    IReadOnlyCollection<string> EntryUrls, IReadOnlyCollection<NewsOpmlAddition> Additions, int Pending,
    bool Reconcile = true)
{
    internal static NewsOpmlSyncResult Unchanged(FeedValidators validators) =>
        new(validators, null, null, [], [], 0, Reconcile: false);
}

internal interface INewsOpmlSyncStore
{
    Task<NewsOpmlSyncState?> ReadForSyncAsync(Guid owner, Guid id, CancellationToken ct);
    Task<Guid[]> FailAsync(JobLease lease, Guid id, string error, CancellationToken ct);
    Task<Guid[]> SaveAsync(JobLease lease, Guid id, NewsOpmlSyncResult result, CancellationToken ct);
}

internal sealed class NewsOpmlListStore(OwnerScopedDbContextFactory contexts, TimeProvider time) : INewsOpmlSyncStore
{
    public Task<List<NewsOpmlListView>> ListAsync(Guid owner, CancellationToken ct = default) =>
        WithDatabaseAsync(owner, ct, db => db.NewsOpmlLists.AsNoTracking().OrderBy(list => list.Title).ThenBy(list => list.Id)
            .Select(list => new NewsOpmlListView(list.Id, list.Url, list.Title, list.LastSuccessfulSyncAtUtc, list.SyncError))
            .ToListAsync(ct));

    public Task<bool> ExistsAsync(Guid owner, string url, CancellationToken ct) =>
        WithDatabaseAsync(owner, ct, db => db.NewsOpmlLists.AnyAsync(list => list.Url == url, ct));

    public Task<bool> InsertAsync(Guid owner, string url, string title, CancellationToken ct) => WithDatabaseAsync(owner, ct, async db =>
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
        if (await db.NewsOpmlLists.AnyAsync(list => list.Url == url, ct))
        {
            return false;
        }
        db.NewsOpmlLists.Add(new NewsOpmlList { OwnerId = owner, Url = url, Title = title });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    });

    /// <summary>Unfollows the list. The database removes the feeds it added; saved digest entries are kept.</summary>
    public Task<bool> RemoveAsync(Guid owner, Guid id, CancellationToken ct = default) => WithDatabaseAsync(owner, ct, async db =>
        await db.NewsOpmlLists.Where(list => list.Id == id).ExecuteDeleteAsync(ct) == 1);

    public Task<NewsOpmlSyncState?> ReadForSyncAsync(Guid owner, Guid id, CancellationToken ct) => WithJobDatabaseAsync(owner, ct, async db =>
    {
        var list = await db.NewsOpmlLists.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct);
        if (list is null)
        {
            return null;
        }
        var entries = await db.NewsSubscriptions.Where(feed => feed.OpmlListId == id && feed.OpmlEntryUrl != null)
            .Select(feed => feed.OpmlEntryUrl!).ToListAsync(ct);
        return new NewsOpmlSyncState(list.Url, list.Title, list.ValidatorUrl, list.ETag, list.LastModified, list.DocumentHash,
            entries.ToHashSet(StringComparer.Ordinal),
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
        WithJobDatabaseAsync(lease.OwnerId, ct, async db =>
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, lease.OwnerId, ct);
        var list = await db.NewsOpmlLists.SingleOrDefaultAsync(item => item.Id == id, ct);
        if (list is null)
        {
            return [];
        }
        if (await lease.LockAsync(db, ct) != JobLeaseState.Held)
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
                await db.NewsSubscriptions.Where(feed => feed.OpmlListId == id
                        && (feed.OpmlEntryUrl == null || !entryUrls.Contains(feed.OpmlEntryUrl)))
                    .ExecuteDeleteAsync(ct);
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
                        OwnerId = lease.OwnerId,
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
        list.ValidatorUrl = complete ? result.Validators?.Url : null;
        list.ETag = complete ? result.Validators?.ETag : null;
        list.LastModified = complete ? result.Validators?.LastModified : null;
        list.DocumentHash = complete ? result.DocumentHash ?? list.DocumentHash : null;
        list.SyncError = complete ? null : result.Pending == 1
            ? "One listed feed couldn't be checked. It will be retried on the next refresh."
            : $"{result.Pending} listed feeds couldn't be checked. They will be retried on the next refresh.";
        list.LastSuccessfulSyncAtUtc = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await db.NewsSubscriptions.Where(feed => feed.OpmlListId == id).OrderBy(feed => feed.Id)
            .Select(feed => feed.Id).ToArrayAsync(ct);
    });

    // Refresh jobs classify raw database failures themselves, so they're not translated here.
    private async Task<T> WithJobDatabaseAsync<T>(Guid owner, CancellationToken ct, Func<TayOsDbContext, Task<T>> operation)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        return await operation(db);
    }

    private Task<T> WithDatabaseAsync<T>(Guid owner, CancellationToken ct, Func<TayOsDbContext, Task<T>> operation) =>
        PersistenceAccessException.TranslateAsync(async () =>
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        return await operation(db);
    });
}
