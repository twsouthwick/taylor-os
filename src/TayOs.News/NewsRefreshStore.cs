using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace TayOs.News;

internal sealed record NewsRefreshOutcome(int Changed, string? Error, bool ErrorIsTransient);
internal sealed record ArticleCandidate(string Key, string? Url, string? Excerpt);
internal sealed record NewsRefreshState(Guid? LastRefreshExecutionId, Guid? LastRefreshJobId, int LastRefreshChangedEntries,
    string? RefreshError, bool RefreshErrorIsTransient, Guid CredentialRevision = default,
    bool FeedSignInRequired = false, NewsCredentialView? FeedAccess = null, NewsCredentialView? ArticleAccess = null);
internal sealed record NewsRefreshAccess(Guid Revision, bool FeedSignInRequired, string? FeedOrigin,
    string? ExpiredArticleOrigin, bool FromInternalFeed = false);

internal interface INewsRefreshStore
{
    Task<NewsRefreshState?> ReadAsync(Guid id, CancellationToken ct);
    Task<NewsRefreshOutcome?> RefreshLocalAsync(JobContext context, Guid id, CancellationToken ct);
    Task<NewsRefreshOutcome?> SaveAsync(JobLease lease, Guid executionId, Guid id, IFeedStateUpdate? stateUpdate,
        IReadOnlyCollection<FeedItem>? items, IReadOnlyDictionary<string, SourceArticle>? articles,
        string? error, bool errorIsTransient, CancellationToken ct, NewsRefreshAccess? access = null);
    Task<IReadOnlyCollection<ArticleCandidate>> ReadCandidatesAsync(Guid subscription,
        IReadOnlyCollection<FeedItem>? items, Func<string?, bool> usesPublisherExcerpt, CancellationToken ct);
}

internal sealed class NewsRefreshStore(IUserData contexts, TimeProvider time, IOwnerChangePublisher changes,
    IJobStateStore? jobs = null) : INewsRefreshStore
{
    internal const int RetainedArticlesPerOwner = 100;
    internal const string PublisherExcerptReason = "Taylor OS doesn't sign in to this publisher, so News shows the feed excerpt.";
    private const int ArticlesPerFeedRefresh = 12;

    public async Task<NewsRefreshState?> ReadAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await NewsLocalFeeds.ActiveWebSubscriptions(db).Where(feed => feed.Id == id)
            .Select(feed => new NewsRefreshState(feed.LastRefreshExecutionId, feed.LastRefreshJobId, feed.LastRefreshChangedEntries, feed.RefreshError,
                feed.RefreshErrorIsTransient, feed.CredentialRevision, feed.FeedSignInRequired,
                Credential(db, id, NewsCredentialUse.Feed).FirstOrDefault(),
                Credential(db, id, NewsCredentialUse.Article).FirstOrDefault())).SingleOrDefaultAsync(ct);
    }

    private static IQueryable<NewsCredentialView> Credential(TayOsDbContextBase db, Guid id, NewsCredentialUse use) =>
        db.NewsCredentials.Where(row => row.SubscriptionId == id && row.Use == use)
            .Select(row => new NewsCredentialView(row.SubscriptionId, row.Use, row.Origin, row.Status, row.AllowRemoteArticleText));

    public async Task<NewsRefreshOutcome?> RefreshLocalAsync(JobContext context, Guid id, CancellationToken ct)
    {
        await using var locked = await contexts.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var lease = context.Job.Lease;
        RequireLeaseOwner(db, lease);
        var source = await context.User.ReadFeedAsync(id, ct);
        if (source is null || !NewsLocalFeeds.IsLocal(source) || source.Features.Get<IFeedEntriesFeature>() is not { } read)
            return null;

        var feed = await db.NewsSubscriptions.SingleOrDefaultAsync(feed => feed.Id == id, ct);
        if (feed is not null && feed.FeedUrl != source.Url.AbsoluteUri)
            throw new InvalidOperationException("A local News source conflicts with an existing subscription.");
        if (feed?.LastRefreshExecutionId == context.Job.ExecutionId)
            return new NewsRefreshOutcome(feed.LastRefreshChangedEntries, null, false);

        if (jobs is null || await jobs.LockLeaseAsync(db, lease, ct) != JobLeaseState.Held)
            throw new OperationCanceledException("The news refresh was cancelled or lost its lease.", ct);

        // Only the typed local reader runs here; local entries never enter the article fetch pipeline.
        var response = await read.ReadAsync(ct);
        if (feed is null)
        {
            feed = new NewsSubscription { OwnerId = db.RequiredOwnerId, Id = id, FeedUrl = source.Url.AbsoluteUri, Title = source.Title };
            db.NewsSubscriptions.Add(feed);
        }
        var now = time.GetUtcNow();
        var items = response.Entries?.Select(item => item with { Url = null }).ToArray() ?? [];
        var articles = items.ToDictionary(item => item.Key, item => item.Excerpt is null
            ? new SourceArticle(ArticleAvailability.Unavailable, "This local source did not provide an excerpt.", null)
            : new SourceArticle(ArticleAvailability.FeedExcerptOnly, "This local source provides an excerpt only.", null));
        var changed = await SaveEntriesAsync(db, feed, items, articles, now, privateFeed: false, ct);
        feed.LastSuccessfulRefreshAtUtc = now;
        feed.LastRefreshExecutionId = context.Job.ExecutionId;
        feed.LastRefreshJobId = lease.JobId;
        feed.LastRefreshChangedEntries = changed;
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(lease.OwnerId, ChangeTopic.News);
        return new NewsRefreshOutcome(changed, null, false);
    }

    public async Task<NewsRefreshOutcome?> SaveAsync(JobLease lease, Guid executionId, Guid id, IFeedStateUpdate? stateUpdate,
        IReadOnlyCollection<FeedItem>? items, IReadOnlyDictionary<string, SourceArticle>? articles,
        string? error, bool errorIsTransient, CancellationToken ct, NewsRefreshAccess? access = null)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        RequireLeaseOwner(db, lease);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        // Lock the feed before the job lease so a subscription edit cannot race the paused check.
        var row = await db.RowLocks.FindForUpdateAsync<NewsSubscription, Guid>(db, id, ct);
        if (row is not { IsPaused: false, FeedSignInRequired: false } feed
            || feed.CredentialRevision != (access?.Revision ?? Guid.Empty)
            || (feed.OpmlListId is { } listId && await db.NewsOpmlLists.AnyAsync(list => list.Id == listId && list.ResumeRequired, ct)))
        {
            return null;
        }

        if (jobs is null || await jobs.LockLeaseAsync(db, lease, ct) != JobLeaseState.Held)
        {
            throw new OperationCanceledException("The news refresh was cancelled or lost its lease.", ct);
        }

        var changed = 0;
        if (error is null)
        {
            var now = time.GetUtcNow();
            if (access is { FromInternalFeed: true })
            {
                // Also mark cached entries when an internal feed returns an unchanged document.
                await db.NewsEntries.Where(entry => entry.SubscriptionId == id && !entry.FromPrivateFeed)
                    .ExecuteUpdateAsync(update => update.SetProperty(entry => entry.FromPrivateFeed, true), ct);
            }
            changed = await SaveEntriesAsync(db, feed, items ?? [], articles!, now,
                access is { FeedOrigin: not null } or { FromInternalFeed: true }, ct);
            await db.ApplyFeedStateAsync(stateUpdate, complete: true, ct);
            feed.LastSuccessfulRefreshAtUtc = now;
        }

        if (access is { FeedSignInRequired: true })
        {
            feed.FeedSignInRequired = true;
            await NewsCredentialStore.ExpireAsync(db, id, NewsCredentialUse.Feed, access.FeedOrigin, ct);
        }
        feed.RefreshError = error;
        feed.RefreshErrorIsTransient = errorIsTransient;
        feed.LastRefreshExecutionId = executionId;
        feed.LastRefreshJobId = lease.JobId;
        feed.LastRefreshChangedEntries = changed;
        await db.SaveChangesAsync(ct);
        if (access?.ExpiredArticleOrigin is { } expiredOrigin)
        {
            await NewsCredentialStore.ExpireAsync(db, id, NewsCredentialUse.Article, expiredOrigin, ct);
        }
        if (articles?.Values.Any(result => result.Article is not null) == true)
        {
            await TrimArticlesAsync(db, ct);
        }
        await tx.CommitAsync(ct);
        changes.Publish(lease.OwnerId, ChangeTopic.News);
        if (access is { FeedSignInRequired: true } or { ExpiredArticleOrigin: not null })
        {
            changes.Publish(lease.OwnerId, ChangeTopic.FeedSources);
        }
        return new NewsRefreshOutcome(changed, feed.RefreshError, feed.RefreshErrorIsTransient);
    }

    private static void RequireLeaseOwner(TayOsDbContextBase db, JobLease lease)
    {
        if (db.CurrentOwnerId != lease.OwnerId)
            throw new UnauthorizedAccessException("A job lease can only be used by its own user.");
    }

    public async Task<IReadOnlyCollection<ArticleCandidate>> ReadCandidatesAsync(Guid subscription,
        IReadOnlyCollection<FeedItem>? items, Func<string?, bool> usesPublisherExcerpt, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        if (!await NewsLocalFeeds.ActiveWebSubscriptions(db).AnyAsync(feed => feed.Id == subscription, ct))
            return [];
        var entries = db.NewsEntries.Where(entry => entry.SubscriptionId == subscription);
        var now = time.GetUtcNow();
        var candidates = new Dictionary<string, ArticleCandidate>();
        // Recheck cached full text and publisher-policy excerpts even if the feed itself is unchanged.
        var cached = entries.Where(entry => entry.ArticleText != null || entry.ArticleReason == PublisherExcerptReason)
            .OrderBy(entry => entry.ArticleText == null).ThenBy(entry => entry.FirstSeenAtUtc).ThenBy(entry => entry.Key)
            .Select(entry => new { entry.Key, entry.Url, entry.Excerpt, UsesPublisherExcerpt = entry.ArticleReason == PublisherExcerptReason });
        await foreach (var entry in cached.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (usesPublisherExcerpt(entry.Url) != entry.UsesPublisherExcerpt)
            {
                candidates.Add(entry.Key, new(entry.Key, entry.Url, entry.Excerpt));
                if (candidates.Count == ArticlesPerFeedRefresh)
                {
                    break;
                }
            }
        }

        var pending = await entries.Where(entry => entry.ArticleStatus == null || entry.ArticleRetryAtUtc <= now)
            .OrderBy(entry => entry.ArticleStatus != null).ThenBy(entry => entry.FirstSeenAtUtc).ThenBy(entry => entry.Key)
            .Select(entry => new ArticleCandidate(entry.Key, entry.Url, entry.Excerpt))
            .Take(ArticlesPerFeedRefresh - candidates.Count).ToListAsync(ct);
        foreach (var candidate in pending)
        {
            candidates.TryAdd(candidate.Key, candidate);
        }
        if (items is { Count: > 0 })
        {
            var keys = items.Select(item => item.Key).ToArray();
            var urls = await entries.Where(entry => keys.Contains(entry.Key))
                .Select(entry => new { entry.Key, entry.Url, entry.ArticleStatus }).ToDictionaryAsync(entry => entry.Key, ct);
            foreach (var item in items)
            {
                if (candidates.ContainsKey(item.Key)
                    || (candidates.Count < ArticlesPerFeedRefresh
                        && (!urls.TryGetValue(item.Key, out var stored) || stored.Url != item.Url || stored.ArticleStatus is null)))
                {
                    candidates[item.Key] = new(item.Key, item.Url, item.Excerpt);
                }
            }
        }

        return candidates.Values;
    }

    private static Task<int> TrimArticlesAsync(TayOsDbContextBase db, CancellationToken ct) =>
        db.NewsEntries.Where(entry => entry.ArticleText != null)
            .OrderByDescending(entry => entry.FirstSeenAtUtc).ThenBy(entry => entry.SubscriptionId).ThenBy(entry => entry.Key)
            .Skip(RetainedArticlesPerOwner)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(entry => entry.ArticleText, (string?)null)
                .SetProperty(entry => entry.ArticleTitle, (string?)null)
                .SetProperty(entry => entry.ArticleAuthor, (string?)null)
                .SetProperty(entry => entry.ArticlePublishedAtUtc, (DateTimeOffset?)null)
                .SetProperty(entry => entry.ArticleReason, "The full article was retrieved, but its text was removed by the retention limit."), ct);

    private static async Task<int> SaveEntriesAsync(TayOsDbContextBase db, NewsSubscription feed,
        IReadOnlyCollection<FeedItem> items, IReadOnlyDictionary<string, SourceArticle> articles,
        DateTimeOffset now, bool privateFeed, CancellationToken ct)
    {
        var keys = items.Select(item => item.Key).Union(articles.Keys).ToArray();
        var stored = await db.NewsEntries.Where(entry => entry.SubscriptionId == feed.Id && keys.Contains(entry.Key))
            .ToDictionaryAsync(entry => entry.Key, ct);
        var changed = new HashSet<string>();
        if (items.Count > 0)
        {
            using var hasher = new NewsContentHasher();
            foreach (var item in items)
            {
                var hash = hasher.ComputeHash(item);
                if (!stored.TryGetValue(item.Key, out var entry))
                {
                    entry = new NewsEntry
                    {
                        OwnerId = feed.OwnerId, SubscriptionId = feed.Id, Key = item.Key, ContentHash = hash,
                        Title = item.Title, FeedTitle = feed.Title, FirstSeenAtUtc = now
                    };
                    db.NewsEntries.Add(entry);
                    stored.Add(item.Key, entry);
                }
                else if (entry.ContentHash == hash && (!privateFeed || entry.FromPrivateFeed))
                {
                    continue;
                }

                if (entry.Url != item.Url || (entry.ArticleStatus is ArticleAvailability.FeedExcerptOnly or ArticleAvailability.Unavailable
                    && (entry.Excerpt is null) != (item.Excerpt is null)))
                {
                    SetArticle(entry, null);
                }
                entry.ContentHash = hash;
                entry.FromPrivateFeed |= privateFeed;
                entry.Title = item.Title;
                entry.Url = item.Url;
                entry.Excerpt = item.Excerpt;
                entry.PublishedAtUtc = item.PublishedAtUtc;
                changed.Add(item.Key);
            }
        }
        foreach (var (key, article) in articles)
        {
            if (stored.TryGetValue(key, out var entry))
            {
                var statusChanged = entry.ArticleStatus != article.Availability || entry.ArticleReason != article.Reason;
                SetArticle(entry, article);
                entry.ArticleRetryAtUtc = article.Retryable ? now.AddHours(1) : null;
                if (statusChanged)
                {
                    changed.Add(key);
                }
            }
        }
        return changed.Count;
    }

    private static void SetArticle(NewsEntry entry, SourceArticle? result)
    {
        entry.ArticleStatus = result?.Availability;
        entry.ArticleReason = result?.Reason;
        entry.ArticleText = result?.Article?.Text;
        entry.ArticleTitle = result?.Article?.Title;
        entry.ArticleAuthor = result?.Article?.Author;
        entry.ArticlePublishedAtUtc = result?.Article?.PublishedAtUtc;
        entry.ArticleRetryAtUtc = null;
        entry.ArticleCredentialOrigin = result?.CredentialOrigin;
    }

}

internal sealed class NewsContentHasher : IBufferWriter<byte>, IDisposable
{
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly Utf8JsonWriter writer;
    private byte[]? buffer;

    internal NewsContentHasher() => writer = new(this);

    internal string ComputeHash<T>(T value)
    {
        JsonSerializer.Serialize(writer, value);
        writer.Reset();
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        hash.GetHashAndReset(digest);
        return Convert.ToHexString(digest);
    }

    // Once the writer advances, the bytes are hashed and the same storage can be reused.
    void IBufferWriter<byte>.Advance(int count) => hash.AppendData(buffer.AsSpan(0, count));

    Memory<byte> IBufferWriter<byte>.GetMemory(int sizeHint) => GetBuffer(sizeHint);

    Span<byte> IBufferWriter<byte>.GetSpan(int sizeHint) => GetBuffer(sizeHint);

    private byte[] GetBuffer(int sizeHint)
    {
        if (buffer is null || buffer.Length < sizeHint)
        {
            var next = ArrayPool<byte>.Shared.Rent(Math.Max(1, sizeHint));
            ReturnBuffer();
            buffer = next;
        }
        return buffer;
    }

    private void ReturnBuffer()
    {
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            buffer = null;
        }
    }

    public void Dispose()
    {
        try
        {
            writer.Dispose();
        }
        finally
        {
            ReturnBuffer();
            hash.Dispose();
        }
    }
}
