using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services.News;

internal enum NewsEditResult { Updated, Missing, Conflict }

/// <param name="Url">The subscription URL: the requested address, or its permanent-redirect target.</param>
internal sealed record ValidatedFeed(string Url, FeedMetadata Metadata);
internal sealed record NewsSubscriptionView(Guid Id, string FeedUrl, string Title, string? SiteUrl, string? Group,
    bool IsPaused, DateTimeOffset? LastSuccessfulRefreshAtUtc, string? RefreshError, uint Version);

internal sealed record NewsDigestEntry(Guid SubscriptionId, string Key, string Title, string FeedTitle, string? Url,
    string? Excerpt, ArticleAvailability? ArticleStatus, string? ArticleReason)
{
    internal string StatusLabel => ArticleStatus switch
    {
        ArticleAvailability.FullArticle => "Full article",
        ArticleAvailability.SignInRequired => "Sign-in required",
        ArticleAvailability.FeedExcerptOnly => "Feed excerpt only",
        ArticleAvailability.Unavailable => "Unavailable",
        _ => Excerpt is null ? "Unavailable" : "Feed excerpt only"
    };
}

internal sealed class NewsSubscriptionStore(OwnerScopedDbContextFactory contexts)
{
    public Task<List<NewsSubscriptionView>> ListAsync(Guid owner, CancellationToken ct = default) =>
        WithDatabaseAsync(owner, ct, db => db.NewsSubscriptions.AsNoTracking().OrderBy(feed => feed.Group).ThenBy(feed => feed.Title)
            .ThenBy(feed => feed.Id).Select(feed => new NewsSubscriptionView(feed.Id, feed.FeedUrl, feed.Title, feed.SiteUrl,
                feed.Group, feed.IsPaused, feed.LastSuccessfulRefreshAtUtc, feed.RefreshError, feed.Version)).ToListAsync(ct));

    public Task<List<NewsDigestEntry>> ReadDigestAsync(Guid owner, CancellationToken ct) =>
        WithDatabaseAsync(owner, ct, db => db.NewsEntries.AsNoTracking().OrderByDescending(entry => entry.FirstSeenAtUtc)
            .ThenByDescending(entry => entry.PublishedAtUtc != null).ThenByDescending(entry => entry.PublishedAtUtc)
            .ThenBy(entry => entry.SubscriptionId).ThenBy(entry => entry.Key).Take(50)
            .Select(entry => new NewsDigestEntry(entry.SubscriptionId, entry.Key, entry.Title, entry.FeedTitle,
                entry.Url, entry.Excerpt, entry.ArticleStatus, entry.ArticleReason)).ToListAsync(ct));

    private Task<T> WithDatabaseAsync<T>(Guid owner, CancellationToken ct, Func<TayOsDbContext, Task<T>> operation) =>
        PersistenceAccessException.TranslateAsync(async () =>
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        return await operation(db);
    });

    public async Task<NewsEditResult> EditAsync(Guid owner, Guid id, uint version, string title, string? group,
        bool paused, CancellationToken ct = default)
    {
        return await WithDatabaseAsync(owner, ct, async db =>
        {
            var feed = await db.NewsSubscriptions.SingleOrDefaultAsync(item => item.Id == id, ct);
            if (feed is null)
            {
                return NewsEditResult.Missing;
            }

            // Compare against the version the edit form started from, not the row just read.
            db.Entry(feed).Property(item => item.Version).OriginalValue = version;
            feed.Title = title;
            feed.Group = string.IsNullOrEmpty(group) ? null : group;
            feed.IsPaused = paused;
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return NewsEditResult.Conflict;
            }
            return NewsEditResult.Updated;
        });
    }

    public Task<bool> RemoveAsync(Guid owner, Guid id, CancellationToken ct = default) => WithDatabaseAsync(owner, ct, async db =>
    {
        // Digests are historical snapshots, not owned children of a subscription.
        return await db.NewsSubscriptions.Where(feed => feed.Id == id).ExecuteDeleteAsync(ct) == 1;
    });

    public Task<HashSet<string>> ExistingAsync(Guid owner, string[] urls, CancellationToken ct) =>
        WithDatabaseAsync(owner, ct, db => ExistingQuery(db, urls).ToHashSetAsync(StringComparer.Ordinal, ct));

    private static IQueryable<string> ExistingQuery(TayOsDbContext db, string[] urls) =>
        db.NewsSubscriptions.Where(feed => urls.Contains(feed.FeedUrl)).Select(feed => feed.FeedUrl);

    public Task<int> InsertAsync(Guid owner, (ValidatedFeed Feed, string? Group)[] candidates, CancellationToken ct) =>
        candidates.Length == 0 ? Task.FromResult(0) : WithDatabaseAsync(owner, ct, async db =>
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
        var existing = await ExistingQuery(db, candidates.Select(candidate => candidate.Feed.Url).ToArray())
            .ToHashSetAsync(StringComparer.Ordinal, ct);
        var newFeeds = candidates.Where(candidate => existing.Add(candidate.Feed.Url))
            .Select(candidate => new NewsSubscription
            {
                OwnerId = owner,
                FeedUrl = candidate.Feed.Url,
                Title = candidate.Feed.Metadata.Title,
                SiteUrl = candidate.Feed.Metadata.SiteUrl,
                Group = candidate.Group
            }).ToArray();
        db.NewsSubscriptions.AddRange(newFeeds);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return newFeeds.Length;
    });
}
