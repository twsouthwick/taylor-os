namespace TayOs.News;

/// <summary>
/// Adds the owner's followed feeds and OPML lists to the user as keyed <see cref="IFeedSource"/> entries, bound through
/// the feed chain. Feed credentials are read in one query, only for sources that need them.
/// </summary>
internal sealed class UserFeedsLink(IUserDbContextFactory contexts, IOwnerChanges changes, FeedSourceBinder binder,
    IServiceProvider services) : IFeatureProvider<IUserFeatureContext>
{
    public async ValueTask AddFeaturesAsync(IUserFeatureContext context, CancellationToken ct)
    {
        // Watch before reading, so a change that commits during the read still fires the sources' token.
        var changed = changes.Watch(ChangeTopic.FeedSources);
        await using var db = await contexts.CreateDbContextAsync(ct);
        var feeds = await db.NewsSubscriptions.AsNoTracking().OrderBy(feed => feed.Id)
            .Select(feed => new
            {
                feed.Id, feed.FeedUrl, feed.Title, feed.CredentialRevision, feed.FeedSignInRequired, feed.IsPaused,
                Origin = db.Set<NewsCredential>().Where(row => row.SubscriptionId == feed.Id && row.Use == NewsCredentialUse.Feed)
                    .Select(row => row.Origin).FirstOrDefault()
            }).ToListAsync(ct);
        var lists = await db.NewsOpmlLists.AsNoTracking().OrderBy(list => list.Id)
            .Select(list => new { list.Id, list.Url, list.Title }).ToListAsync(ct);

        var needed = feeds.Where(feed => !feed.IsPaused && !feed.FeedSignInRequired && feed.Origin is not null)
            .Select(feed => (feed.Id, feed.CredentialRevision, feed.Origin!)).ToArray();
        // The credential store and its data protection are resolved only when a source has a feed credential.
        var store = needed.Length == 0 ? null : services.GetRequiredService<NewsCredentialStore>();
        var inputs = store is null ? new Dictionary<Guid, NewsCredentialInput>() : await store.ReadFeedCredentialsAsync(needed, ct);

        var features = context.Host.Features;
        foreach (var feed in feeds)
        {
            var credential = store is not null && feed.Origin is { } origin && inputs.TryGetValue(feed.Id, out var input)
                ? new NewsRequestCredential(origin, input, token =>
                    store.IsCurrentAsync(feed.Id, feed.CredentialRevision, NewsCredentialUse.Feed, origin, token))
                : null;
            features.AddFeed(await binder.BindAsync(FeedSourceKind.Feed, FeedAddress.Parse(feed.FeedUrl), feed.Id, feed.Title,
                changed, ct, feed.CredentialRevision, feed.FeedSignInRequired || feed.Origin is not null, credential, feed.IsPaused));
        }
        foreach (var list in lists)
        {
            features.AddFeed(await binder.BindAsync(FeedSourceKind.Opml, FeedAddress.Parse(list.Url), list.Id, list.Title,
                changed, ct));
        }
    }
}
