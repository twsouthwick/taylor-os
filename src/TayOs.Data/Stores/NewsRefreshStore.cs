using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services.News;

/// <param name="OpmlListIds">Followed OPML lists to read first; null in jobs queued before lists existed.</param>
internal sealed record NewsRefreshPayload(Guid[] SubscriptionIds, Guid[]? OpmlListIds = null);
internal sealed record NewsRefreshOutcome(int Changed, string? Error, bool ErrorIsTransient);
internal sealed record ArticleCandidate(string Key, string? Url, string? Excerpt);
internal sealed record NewsRefreshState(string FeedUrl, string? ValidatorUrl, string? ETag, DateTimeOffset? LastModified,
    string? DocumentHash, Guid? LastRefreshExecutionId, Guid? LastRefreshJobId, int LastRefreshChangedEntries,
    string? RefreshError, bool RefreshErrorIsTransient, Guid CredentialRevision = default,
    bool FeedSignInRequired = false, NewsCredentialView? FeedAccess = null, NewsCredentialView? ArticleAccess = null);
internal sealed record NewsRefreshAccess(Guid Revision, bool FeedSignInRequired, string? FeedOrigin,
    string? ExpiredArticleOrigin, bool FromInternalFeed = false);

internal interface INewsRefreshStore
{
    Task<NewsRefreshState?> ReadAsync(Guid owner, Guid id, CancellationToken ct);
    Task<NewsRefreshOutcome?> SaveAsync(JobLease lease, Guid executionId, Guid id, FeedValidators? validators,
        string? documentHash, IReadOnlyCollection<FeedItem>? items, IReadOnlyDictionary<string, SourceArticle>? articles,
        string? error, bool errorIsTransient, CancellationToken ct, NewsRefreshAccess? access = null,
        IReadOnlyCollection<PublisherSessionFence>? expiredSessions = null);
    Task<IReadOnlyCollection<ArticleCandidate>> ReadCandidatesAsync(Guid owner, Guid subscription,
        IReadOnlyCollection<FeedItem>? items, CancellationToken ct);
}

internal sealed class NewsRefreshStore(OwnerScopedDbContextFactory contexts, TimeProvider time, IOwnerChangePublisher changes) : INewsRefreshStore
{
    internal const int RetainedArticlesPerOwner = 100;
    private const int ArticlesPerFeedRefresh = 12;

    public async Task<NewsRefreshState?> ReadAsync(Guid owner, Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        return await db.NewsSubscriptions.Where(feed => feed.Id == id && !feed.IsPaused)
            .Select(feed => new NewsRefreshState(feed.FeedUrl, feed.ValidatorUrl, feed.ETag, feed.LastModified, feed.DocumentHash,
                feed.LastRefreshExecutionId, feed.LastRefreshJobId, feed.LastRefreshChangedEntries, feed.RefreshError,
                feed.RefreshErrorIsTransient, feed.CredentialRevision, feed.FeedSignInRequired,
                Credential(db, id, NewsCredentialUse.Feed).FirstOrDefault(),
                Credential(db, id, NewsCredentialUse.Article).FirstOrDefault())).SingleOrDefaultAsync(ct);
    }

    private static IQueryable<NewsCredentialView> Credential(TayOsDbContext db, Guid id, NewsCredentialUse use) =>
        db.NewsCredentials.Where(row => row.SubscriptionId == id && row.Use == use)
            .Select(row => new NewsCredentialView(row.SubscriptionId, row.Use, row.Origin, row.Status, row.AllowRemoteArticleText));

    public async Task<NewsRefreshOutcome?> SaveAsync(JobLease lease, Guid executionId, Guid id, FeedValidators? validators,
        string? documentHash, IReadOnlyCollection<FeedItem>? items, IReadOnlyDictionary<string, SourceArticle>? articles,
        string? error, bool errorIsTransient, CancellationToken ct, NewsRefreshAccess? access = null,
        IReadOnlyCollection<PublisherSessionFence>? expiredSessions = null)
    {
        await using var db = await contexts.CreateDbContextAsync(lease.OwnerId, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, lease.OwnerId, ct);
        // Lock the feed before the job lease so a subscription edit cannot race the paused check.
        var rows = await db.NewsSubscriptions.FromSql($"""
            SELECT *, xmin FROM news_subscriptions WHERE "OwnerId" = {lease.OwnerId} AND "Id" = {id} FOR UPDATE
            """).ToListAsync(ct);
        if (rows.SingleOrDefault() is not { IsPaused: false, FeedSignInRequired: false } feed
            || feed.CredentialRevision != (access?.Revision ?? Guid.Empty))
        {
            // The publisher rejected these sessions even though this feed's results are discarded.
            if (await ExpireSessionsAsync(db, expiredSessions, ct))
            {
                await tx.CommitAsync(ct);
                changes.Publish(lease.OwnerId, ChangeTopic.News);
            }
            return null;
        }

        if (await lease.LockAsync(db, ct) != JobLeaseState.Held)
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
            changed = await SaveEntriesAsync(db, feed, items ?? [], await CurrentSessionResultsAsync(db, articles!, ct), now,
                access is { FeedOrigin: not null } or { FromInternalFeed: true }, ct);
            feed.ValidatorUrl = validators!.Url;
            feed.ETag = validators.ETag;
            feed.LastModified = validators.LastModified;
            feed.DocumentHash = documentHash ?? feed.DocumentHash;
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
        // Expire in the same transaction as the results, so a committed run never leaves a rejected session connected,
        // and after them, so this run's results for the publisher return to sign-in required too.
        await ExpireSessionsAsync(db, expiredSessions, ct);
        if (articles?.Values.Any(result => result.Article is not null) == true)
        {
            await TrimArticlesAsync(db, ct);
        }
        await tx.CommitAsync(ct);
        changes.Publish(lease.OwnerId, ChangeTopic.News);
        return new NewsRefreshOutcome(changed, feed.RefreshError, feed.RefreshErrorIsTransient);
    }

    private static async Task<bool> ExpireSessionsAsync(TayOsDbContext db, IReadOnlyCollection<PublisherSessionFence>? sessions,
        CancellationToken ct)
    {
        var expired = false;
        foreach (var session in sessions ?? [])
        {
            if (session.Revision is { } revision)
            {
                expired |= await NewsPublisherSessionStore.ExpireAsync(db, session.PublisherId, revision,
                    NewsPublisherSessionStore.SignInReason, ct);
            }
        }
        return expired;
    }

    /// <summary>
    /// Drops supported-publisher results read under a session that has since changed, such as by sign-out or signing in
    /// again, so a slow fetch can't overwrite that change. The owner lock is held, so sessions can't change until commit.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, SourceArticle>> CurrentSessionResultsAsync(TayOsDbContext db,
        IReadOnlyDictionary<string, SourceArticle> articles, CancellationToken ct)
    {
        if (!articles.Values.Any(article => article.Fence is not null))
        {
            return articles;
        }
        var current = await db.NewsPublisherSessions
            .Where(row => row.Status == NewsCredentialStatus.Connected && row.ProtectedState != null)
            .Select(row => new { row.PublisherId, row.Revision })
            .ToDictionaryAsync(row => row.PublisherId, row => (Guid?)row.Revision, StringComparer.Ordinal, ct);
        return articles.Where(pair => pair.Value.Fence is not { } fence
                || current.GetValueOrDefault(fence.PublisherId) == fence.Revision)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    public async Task<IReadOnlyCollection<ArticleCandidate>> ReadCandidatesAsync(Guid owner, Guid subscription,
        IReadOnlyCollection<FeedItem>? items, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        var entries = db.NewsEntries.Where(entry => entry.SubscriptionId == subscription);
        var now = time.GetUtcNow();
        var pending = await entries.Where(entry => entry.ArticleStatus == null || entry.ArticleRetryAtUtc <= now)
            .OrderBy(entry => entry.ArticleStatus != null).ThenBy(entry => entry.FirstSeenAtUtc).ThenBy(entry => entry.Key)
            .Select(entry => new ArticleCandidate(entry.Key, entry.Url, entry.Excerpt))
            .Take(ArticlesPerFeedRefresh).ToListAsync(ct);
        var candidates = pending.ToDictionary(entry => entry.Key);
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

    private static Task<int> TrimArticlesAsync(TayOsDbContext db, CancellationToken ct) =>
        db.NewsEntries.Where(entry => entry.ArticleText != null)
            .OrderByDescending(entry => entry.FirstSeenAtUtc).ThenBy(entry => entry.SubscriptionId).ThenBy(entry => entry.Key)
            .Skip(RetainedArticlesPerOwner)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(entry => entry.ArticleText, (string?)null)
                .SetProperty(entry => entry.ArticleTitle, (string?)null)
                .SetProperty(entry => entry.ArticleAuthor, (string?)null)
                .SetProperty(entry => entry.ArticlePublishedAtUtc, (DateTimeOffset?)null)
                .SetProperty(entry => entry.ArticleReason, "The full article was retrieved, but its text was removed by the retention limit."), ct);

    private static async Task<int> SaveEntriesAsync(TayOsDbContext db, NewsSubscription feed,
        IReadOnlyCollection<FeedItem> items, IReadOnlyDictionary<string, SourceArticle> articles,
        DateTimeOffset now, bool privateFeed, CancellationToken ct)
    {
        var keys = items.Select(item => item.Key).Union(articles.Keys).ToArray();
        var stored = await db.NewsEntries.Where(entry => entry.SubscriptionId == feed.Id && keys.Contains(entry.Key))
            .ToDictionaryAsync(entry => entry.Key, ct);
        var changed = new HashSet<string>();
        foreach (var item in items)
        {
            var hash = item.ContentHash();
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
        entry.ArticlePublisherId = result?.PublisherId;
    }

}
