using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services.News;

internal sealed class NewsSubscriptionStore(OwnerScopedDbContextFactory contexts, TimeProvider time)
{
    internal sealed record ModelArticleInput(string Key, string Text, string Label);

    public Task<List<NewsSubscriptionView>> ListAsync(Guid owner, CancellationToken ct = default) =>
        WithDatabaseAsync(owner, ct, db => db.NewsSubscriptions.AsNoTracking().OrderBy(feed => feed.Group).ThenBy(feed => feed.Title)
            .ThenBy(feed => feed.Id).Select(feed => new NewsSubscriptionView(feed.Id, feed.FeedUrl, feed.Title, feed.SiteUrl,
                feed.Group, feed.IsPaused, feed.LastSuccessfulRefreshAtUtc, feed.RefreshError, feed.Version,
                feed.FeedSignInRequired, feed.OpmlListId)).ToListAsync(ct));

    public Task<List<NewsDigestEntry>> ReadDigestAsync(Guid owner, CancellationToken ct) =>
        WithDatabaseAsync(owner, ct, db => db.NewsEntries.AsNoTracking().OrderByDescending(entry => entry.FirstSeenAtUtc)
            .ThenByDescending(entry => entry.PublishedAtUtc != null).ThenByDescending(entry => entry.PublishedAtUtc)
            .ThenBy(entry => entry.SubscriptionId).ThenBy(entry => entry.Key).Take(50)
            .Select(entry => new NewsDigestEntry(entry.SubscriptionId, entry.Key, entry.Title, entry.FeedTitle,
                entry.Url, entry.Excerpt, entry.ArticleStatus, entry.ArticleReason,
                entry.ArticleCredentialOrigin, entry.FromPrivateFeed, entry.ArticlePublisherId)).ToListAsync(ct));

    // Call at model dispatch, not at queue time: consent is not carried in the job payload.
    internal Task<ModelArticleInput?> ReadModelInputAsync(Guid owner, Guid subscription, string key, CancellationToken ct) =>
        WithDatabaseAsync(owner, ct, async db =>
        {
            var now = time.GetUtcNow();
            var source = await db.NewsEntries
                .Where(entry => entry.SubscriptionId == subscription && entry.Key == key && !entry.FromPrivateFeed)
                .Select(entry => new
                {
                    entry.Excerpt,
                    Text = entry.ArticleCredentialOrigin == null
                        || (entry.ArticlePublisherId == null && db.NewsCredentials.Any(row => row.SubscriptionId == subscription
                            && row.Use == NewsCredentialUse.Article && row.Origin == entry.ArticleCredentialOrigin
                            && row.Status == NewsCredentialStatus.Connected && row.AllowRemoteArticleText))
                        || (entry.ArticlePublisherId != null && db.NewsPublisherSessions.Any(row =>
                            row.PublisherId == entry.ArticlePublisherId && row.Origin == entry.ArticleCredentialOrigin
                            && row.Status == NewsCredentialStatus.Connected && row.AllowRemoteArticleText
                            && (row.ExpiresAtUtc == null || row.ExpiresAtUtc > now)))
                        ? entry.ArticleText : null
                }).SingleOrDefaultAsync(ct);
            return source switch
            {
                { Text: { } text } => new ModelArticleInput(key, text, "Full article"),
                { Excerpt: { } excerpt } => new ModelArticleInput(key, excerpt, "Feed excerpt only"),
                _ => null
            };
        });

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
        // Digests are historical snapshots, not owned children of a subscription. A list's feeds leave with the list.
        return await db.NewsSubscriptions.Where(feed => feed.Id == id && feed.OpmlListId == null).ExecuteDeleteAsync(ct) == 1;
    });

    public Task<HashSet<string>> ExistingAsync(Guid owner, string[] urls, CancellationToken ct) =>
        WithDatabaseAsync(owner, ct, db => ExistingQuery(db, urls).ToHashSetAsync(StringComparer.Ordinal, ct));

    private static IQueryable<string> ExistingQuery(TayOsDbContext db, string[] urls) =>
        db.NewsSubscriptions.Where(feed => urls.Contains(feed.FeedUrl)).Select(feed => feed.FeedUrl);

    // The owner lock serializes concurrent imports, so the duplicate check holds until the insert commits.
    public Task<int> InsertAsync(Guid owner, (ValidatedFeed Feed, string? Group)[] candidates, CancellationToken ct) =>
        candidates.Length == 0 ? Task.FromResult(0) : PersistenceAccessException.TranslateAsync(async () =>
    {
        await using var locked = await contexts.CreateOwnerLockedAsync(owner, ct);
        var db = locked.Db;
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
        await locked.CommitAsync(ct);
        return newFeeds.Length;
    });
}
