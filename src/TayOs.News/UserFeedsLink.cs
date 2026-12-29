using Microsoft.Extensions.Primitives;

namespace TayOs.News;

internal sealed class NewsTodaySource : ITodaySourceRequirement
{
    public async Task<bool> HasSourceAsync(ITayOsUser user, CancellationToken ct) =>
        (await user.ReadFeedsAsync(ct)).Count > 0;
}

/// <summary>Adds the owner's followed feeds and OPML lists to the user as keyed entries when the scope opens.</summary>
internal sealed class UserFeedsLink : IFeatureProvider<IUserFeatureContext>
{
    public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        context.Watch(ChangeTopic.FeedSources);
        var entries = new UserFeedEntries(context.Host);
        await entries.LoadAsync(ct);
        context.Host.Features.Set(entries);
        context.Host.Features.Set<IUserFeedRefresh>(entries);
        await next();
    }
}

/// <summary>
/// Binds the owner's sources through the feed chain and keeps them as keyed <see cref="IFeedSource"/> entries on the user.
/// Feed credentials are read in one query, only for sources that need them. Once the feed-source change token fires, the
/// next refresh rebinds only these entries; the user's other features are left alone.
/// </summary>
internal sealed class UserFeedEntries(ITayOsUser user) : IUserFeedRefresh
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IChangeToken? _changed;
    private Guid[] _ids = [];

    public async Task RefreshAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _changed) is { HasChanged: false })
        {
            return;
        }
        await LoadAsync(ct);
    }

    /// <summary>Rebinds the feed entries even if the change token hasn't fired yet, such as after another instance's change.</summary>
    internal Task ReloadAsync(CancellationToken ct) => LoadAsync(ct, force: true);

    internal async Task LoadAsync(CancellationToken ct, bool force = false)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!force && _changed is { HasChanged: false })
            {
                return;
            }

            // Watch before reading, so a change that commits during the read still fires the sources' token.
            var changed = user.Changes.Watch(ChangeTopic.FeedSources);
            var sources = await BindAllAsync(changed, ct);
            foreach (var id in _ids)
            {
                await user.Features.RemoveFeedAsync(id);
            }
            foreach (var source in sources)
            {
                user.Features.AddFeed(source);
            }
            _ids = [.. sources.Select(source => source.Id)];
            Volatile.Write(ref _changed, changed);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<IFeedSource>> BindAllAsync(IChangeToken changed, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var opmlLists = db.NewsOpmlLists;
        var feeds = await NewsLocalFeeds.WebSubscriptions(db).AsNoTracking().OrderBy(feed => feed.Id)
            .Select(feed => new
            {
                feed.Id, feed.FeedUrl, feed.Title, feed.CredentialRevision, feed.FeedSignInRequired,
                IsPaused = feed.IsPaused || opmlLists.Any(list => list.Id == feed.OpmlListId && list.ResumeRequired),
                Origin = db.Set<NewsCredential>().Where(row => row.SubscriptionId == feed.Id && row.Use == NewsCredentialUse.Feed)
                    .Select(row => row.Origin).FirstOrDefault()
            }).ToListAsync(ct);
        var lists = await opmlLists.AsNoTracking().OrderBy(list => list.Id)
            .Select(list => new { list.Id, list.Url, list.Title, list.ResumeRequired }).ToListAsync(ct);

        if (feeds.Count + lists.Count == 0)
            return [];

        var news = UserNews.Of(user);
        var binder = news.Binder;
        var needed = feeds.Where(feed => !feed.IsPaused && !feed.FeedSignInRequired && feed.Origin is not null)
            .Select(feed => (feed.Id, feed.CredentialRevision, feed.Origin!)).ToArray();
        // The credential store and its data protection are resolved only when a source has a feed credential.
        var store = needed.Length == 0 ? null : news.CredentialStore;
        var inputs = store is null ? new Dictionary<Guid, NewsCredentialInput>() : await store.ReadFeedCredentialsAsync(needed, ct);

        var sources = new List<IFeedSource>(feeds.Count + lists.Count);
        try
        {
            foreach (var feed in feeds)
            {
                var credential = store is not null && feed.Origin is { } origin && inputs.TryGetValue(feed.Id, out var input)
                    ? new NewsRequestCredential(origin, input, token =>
                        store.IsCurrentAsync(feed.Id, feed.CredentialRevision, NewsCredentialUse.Feed, origin, token))
                    : null;
                sources.Add(await binder.BindAsync(FeedSourceKind.Feed, FeedAddress.Parse(feed.FeedUrl), feed.Id, feed.Title,
                    changed, ct, feed.CredentialRevision, feed.FeedSignInRequired || feed.Origin is not null, credential, feed.IsPaused,
                    token => CanReadAsync(feed.Id, feed.CredentialRevision, token)));
            }
            foreach (var list in lists)
                sources.Add(await binder.BindAsync(FeedSourceKind.Opml, FeedAddress.Parse(list.Url), list.Id, list.Title, changed, ct,
                    paused: list.ResumeRequired, canRead: token => CanReadAsync(list.Id, null, token)));
            return sources;
        }
        catch
        {
            foreach (var source in sources)
                await FeatureHostLifetime.ReleaseAsync(source);
            throw;
        }
    }

    private async Task<bool> CanReadAsync(Guid id, Guid? revision, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return revision is { } current
            ? await NewsLocalFeeds.ActiveWebSubscriptions(db).AnyAsync(feed =>
                feed.Id == id && !feed.FeedSignInRequired && feed.CredentialRevision == current, ct)
            : await db.NewsOpmlLists.AnyAsync(list => list.Id == id && !list.ResumeRequired, ct);
    }
}
