namespace TayOs.News;

/// <summary>Provider-owned keyed sources use an opaque identity, not an HTTP subscription address.</summary>
internal static class NewsLocalFeeds
{
    private const string Scheme = "local-feed";
    internal const string Prefix = Scheme + ":";

    internal static bool IsLocal(IFeedSource source) => source.Url.Scheme == Scheme;

    internal static IQueryable<NewsSubscription> WebSubscriptions(TayOsDbContextBase db) =>
        db.NewsSubscriptions.Where(feed => !feed.FeedUrl.StartsWith(Prefix));

    internal static IQueryable<NewsSubscription> ActiveWebSubscriptions(TayOsDbContextBase db)
    {
        var lists = db.NewsOpmlLists;
        return WebSubscriptions(db).Where(feed => !feed.IsPaused && !lists.Any(list =>
            list.OwnerId == feed.OwnerId && list.Id == feed.OpmlListId && list.ResumeRequired));
    }

    internal static async Task<IFeedSource[]> ReadAsync(ITayOsUser user, CancellationToken ct) =>
        [.. (await user.ReadFeedsAsync(ct)).Where(IsLocal)];

    internal static NewsSubscriptionView Unrefreshed(IFeedSource source) =>
        new(source.Id, "", source.Title, null, null, false, null, null, 0);
}
