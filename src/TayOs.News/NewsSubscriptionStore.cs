
namespace TayOs.News;

internal sealed class NewsSubscriptionStore(IUserData contexts, IOwnerChangePublisher? changes = null,
    IEnumerable<IDbFeedStateCleanup>? feedState = null) : INewsFeedStore
{
    internal sealed record ModelArticleInput(string Key, string Text, string Label);
    internal sealed record ModelFeedExcerpt(string Key, string Title, string? Excerpt, DateTimeOffset Timestamp, string? Url);

    public Task<IReadOnlyList<NewsSubscriptionView>> ListAsync(IReadOnlyCollection<Guid> localIds, CancellationToken ct)
    {
        var authorized = localIds.ToArray();
        return WithDatabaseAsync<IReadOnlyList<NewsSubscriptionView>>(ct, async db =>
        {
            return await db.NewsSubscriptions.AsNoTracking()
                .Where(feed => !feed.FeedUrl.StartsWith(NewsLocalFeeds.Prefix) || authorized.Contains(feed.Id))
                .OrderBy(feed => feed.Group).ThenBy(feed => feed.Title).ThenBy(feed => feed.Id)
                .Select(feed => new NewsSubscriptionView(feed.Id, feed.FeedUrl.StartsWith(NewsLocalFeeds.Prefix) ? "" : feed.FeedUrl, feed.Title, feed.SiteUrl,
                    feed.Group, feed.IsPaused, feed.LastSuccessfulRefreshAtUtc, feed.RefreshError, feed.Version,
                    feed.FeedSignInRequired, feed.OpmlListId)).ToListAsync(ct);
        });
    }

    public Task<bool> AnyAsync(CancellationToken ct) => WithDatabaseAsync(ct, db => NewsLocalFeeds.WebSubscriptions(db).AnyAsync(ct));

    public Task<IReadOnlyList<NewsDigestEntry>> ReadDigestAsync(IReadOnlyCollection<Guid> localIds, CancellationToken ct)
    {
        var authorized = localIds.ToArray();
        return WithDatabaseAsync<IReadOnlyList<NewsDigestEntry>>(ct, async db => await db.NewsEntries.AsNoTracking()
            .Where(entry => authorized.Contains(entry.SubscriptionId)
                || !db.Set<NewsSubscription>().Any(feed => feed.Id == entry.SubscriptionId && feed.FeedUrl.StartsWith(NewsLocalFeeds.Prefix)))
            .OrderByDescending(entry => entry.FirstSeenAtUtc)
            .ThenByDescending(entry => entry.PublishedAtUtc != null).ThenByDescending(entry => entry.PublishedAtUtc)
            .ThenBy(entry => entry.SubscriptionId).ThenBy(entry => entry.Key).Take(50)
            .Select(entry => new NewsDigestEntry(entry.SubscriptionId, entry.Key, entry.Title, entry.FeedTitle,
                entry.Url, entry.Excerpt, entry.ArticleStatus, entry.ArticleReason,
                entry.ArticleCredentialOrigin, entry.FromPrivateFeed)).ToListAsync(ct));
    }

    internal Task<Guid?> ReadModelFeedRevisionAsync(Guid subscription, CancellationToken ct) =>
        WithDatabaseAsync(ct, db => ModelFeeds(db).Where(feed => feed.Id == subscription)
            .Select(feed => (Guid?)feed.CredentialRevision).SingleOrDefaultAsync(ct));

    internal Task<List<ModelFeedChoice>> ListModelFeedsAsync(CancellationToken ct) =>
        WithDatabaseAsync(ct, db => ModelFeeds(db).Where(feed => feed.LastSuccessfulRefreshAtUtc != null)
            .OrderBy(feed => feed.Title).ThenBy(feed => feed.Id)
            .Select(feed => new ModelFeedChoice(feed.Id, feed.Title)).ToListAsync(ct));

    internal sealed record ModelFeedChoice(Guid Id, string Title);

    internal Task<List<ModelFeedExcerpt>> ReadModelFeedExcerptsAsync(Guid subscription, int limit, CancellationToken ct) =>
        WithDatabaseAsync(ct, db => db.NewsEntries.AsNoTracking()
            .Where(entry => entry.SubscriptionId == subscription && !entry.FromPrivateFeed
                && ModelFeeds(db).Any(feed => feed.Id == subscription))
            .OrderByDescending(entry => entry.PublishedAtUtc ?? entry.FirstSeenAtUtc).ThenBy(entry => entry.Key)
            .Take(limit).Select(entry => new ModelFeedExcerpt(entry.Key, entry.Title, entry.Excerpt,
                entry.PublishedAtUtc ?? entry.FirstSeenAtUtc, entry.Url)).ToListAsync(ct));

    private static IQueryable<NewsSubscription> ModelFeeds(TayOsDbContextBase db) =>
        NewsLocalFeeds.ActiveWebSubscriptions(db).AsNoTracking().Where(feed => !feed.FeedSignInRequired
            && !db.Set<NewsCredential>().Any(credential => credential.SubscriptionId == feed.Id
                && credential.Use == NewsCredentialUse.Feed && credential.Status == NewsCredentialStatus.Connected));

    // Call at model dispatch, not at queue time: consent is not carried in the job payload.
    internal Task<ModelArticleInput?> ReadModelInputAsync(Guid subscription, string key, CancellationToken ct) =>
        WithDatabaseAsync(ct, async db =>
        {
            var source = await db.NewsEntries
                .Where(entry => entry.SubscriptionId == subscription && entry.Key == key && !entry.FromPrivateFeed
                    && !db.Set<NewsSubscription>().Any(feed => feed.Id == subscription && feed.FeedUrl.StartsWith(NewsLocalFeeds.Prefix)))
                .Select(entry => new
                {
                    entry.Excerpt,
                    Text = entry.ArticleCredentialOrigin == null
                        || db.Set<NewsCredential>().Any(row => row.SubscriptionId == subscription
                            && row.Use == NewsCredentialUse.Article && row.Origin == entry.ArticleCredentialOrigin
                            && row.Status == NewsCredentialStatus.Connected && row.AllowRemoteArticleText)
                        ? entry.ArticleText : null
                }).SingleOrDefaultAsync(ct);
            return source switch
            {
                { Text: { } text } => new ModelArticleInput(key, text, "Full article"),
                { Excerpt: { } excerpt } => new ModelArticleInput(key, excerpt, "Feed excerpt only"),
                _ => null
            };
        });

    private Task<T> WithDatabaseAsync<T>(CancellationToken ct, Func<TayOsDbContextBase, Task<T>> operation) =>
        PersistenceAccessException.TranslateAsync(async () =>
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await operation(db);
    });

    public async Task<NewsEditResult> EditAsync(Guid id, uint version, string title, string? group,
        bool paused, CancellationToken ct = default)
    {
        return await WithDatabaseAsync(ct, async db =>
        {
            var feed = await NewsLocalFeeds.WebSubscriptions(db).SingleOrDefaultAsync(item => item.Id == id, ct);
            if (feed is null)
            {
                return NewsEditResult.Missing;
            }

            // Compare against the version the edit form started from, not the row just read.
            db.Entry(feed).Property(item => item.Version).OriginalValue = version;
            feed.Title = title;
            feed.Group = string.IsNullOrEmpty(group) ? null : group;
            if (feed.IsPaused != paused)
            {
                // A resumed feed must not revive access captured before the owner paused it.
                feed.CredentialRevision = Guid.NewGuid();
            }
            feed.IsPaused = paused;
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return NewsEditResult.Conflict;
            }
            changes?.Publish(db.RequiredOwnerId, ChangeTopic.FeedSources);
            return NewsEditResult.Updated;
        });
    }

    public Task<bool> RemoveAsync(Guid id, CancellationToken ct = default) => WithDatabaseAsync(ct, async db =>
    {
        // Digests are historical snapshots, not owned children of a subscription. A list's feeds leave with the list.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var removed = await NewsLocalFeeds.WebSubscriptions(db).Where(feed => feed.Id == id && feed.OpmlListId == null).ExecuteDeleteAsync(ct) == 1;
        if (!removed)
        {
            return false;
        }
        await NewsFeedState.RemoveAsync(db, feedState, [id], ct);
        await tx.CommitAsync(ct);
        changes?.Publish(db.RequiredOwnerId, ChangeTopic.FeedSources);
        return true;
    });

    public Task<IReadOnlySet<string>> ExistingAsync(IReadOnlyCollection<string> urls, CancellationToken ct) =>
        WithDatabaseAsync<IReadOnlySet<string>>(ct, async db =>
            await ExistingQuery(db, [.. urls]).ToHashSetAsync(StringComparer.Ordinal, ct));

    private static IQueryable<string> ExistingQuery(TayOsDbContextBase db, string[] urls) =>
        db.NewsSubscriptions.Where(feed => urls.Contains(feed.FeedUrl)).Select(feed => feed.FeedUrl);

    // The owner lock serializes concurrent imports, so the duplicate check holds until the insert commits.
    public Task<IReadOnlyList<Guid>> InsertAsync(IReadOnlyList<NewsFeedToFollow> candidates, CancellationToken ct) =>
        candidates.Count == 0 ? Task.FromResult<IReadOnlyList<Guid>>([]) : PersistenceAccessException.TranslateAsync<IReadOnlyList<Guid>>(async () =>
    {
        await using var locked = await contexts.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var existing = await ExistingQuery(db, candidates.Select(candidate => candidate.Feed.Url).ToArray())
            .ToHashSetAsync(StringComparer.Ordinal, ct);
        var newFeeds = candidates.Where(candidate => existing.Add(candidate.Feed.Url))
            .Select(candidate => new NewsSubscription
            {
                FeedUrl = candidate.Feed.Url,
                Title = candidate.Feed.Metadata.Title,
                SiteUrl = candidate.Feed.Metadata.SiteUrl,
                Group = candidate.Group
            }).ToArray();
        db.NewsSubscriptions.AddRange(newFeeds);
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        if (newFeeds.Length != 0)
            changes?.Publish(db.RequiredOwnerId, ChangeTopic.FeedSources);
        return [.. newFeeds.Select(feed => feed.Id)];
    });

    // The feed chain reads these without translating failures, as it did before they moved behind the store.
    public async Task<IReadOnlyList<NewsFollowedFeed>> ListFollowedAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await NewsLocalFeeds.WebSubscriptions(db).AsNoTracking().OrderBy(feed => feed.Id)
            .Select(feed => new NewsFollowedFeed(feed.Id, feed.FeedUrl, feed.Title, feed.CredentialRevision,
                feed.FeedSignInRequired, feed.IsPaused,
                db.Set<NewsCredential>().Where(row => row.SubscriptionId == feed.Id && row.Use == NewsCredentialUse.Feed)
                    .Select(row => row.Origin).FirstOrDefault()))
            .ToListAsync(ct);
    }

    public async Task<bool> CanReadAsync(Guid id, Guid credentialRevision, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await NewsLocalFeeds.ActiveWebSubscriptions(db).AnyAsync(feed =>
            feed.Id == id && !feed.FeedSignInRequired && feed.CredentialRevision == credentialRevision, ct);
    }
}
