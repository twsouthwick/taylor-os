using TayOs.Feeds;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's saved News refresh state and entries, kept with the owner's <see cref="InMemoryNewsFeedStore"/> and
/// <see cref="InMemoryNewsFetchCredentials"/> as the real store keeps them on the same rows. Saves check the owner,
/// that the feed is active and that its credential revision still matches, then the lease (<see cref="LeaseHeld"/>).
/// An entry changes when its fields or its article's status change. A retryable article is retried an hour
/// after it's saved, and a rejected sign-in returns its saved articles to the feed excerpt. Candidates are unread,
/// due-for-retry and new or changed entries, up to 12; publisher-policy rechecks and article retention aren't modeled. There are no local
/// sources. Keep PostgreSQL tests for the content hash, candidate order and the row and lease locks.
/// </summary>
public sealed class InMemoryNewsRefreshStore : INewsRefreshStore
{
    private const int ArticlesPerFeedRefresh = 12;
    private const string ExpiredExcerptReason = "The saved credentials for this source stopped working, so News shows the feed excerpt.";

    private readonly Guid _ownerId;
    private readonly IOwnerChangePublisher _changes;
    private readonly InMemoryNewsFeedStore _feeds;
    private readonly InMemoryNewsFetchCredentials _credentials;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, NewsRefreshState> _states = [];
    private readonly Dictionary<(Guid Subscription, string Key), Entry> _entries = [];
    private readonly List<(NewsRefreshFence Fence, Guid Id, NewsRefreshSave Save)> _saves = [];

    private sealed record Entry(FeedItem Item, string FeedTitle, SourceArticle? Article, bool FromPrivateFeed,
        DateTimeOffset? RetryAtUtc = null);

    public InMemoryNewsRefreshStore(Guid ownerId, IOwnerChangePublisher changes, InMemoryNewsFeedStore feeds,
        InMemoryNewsFetchCredentials credentials, TimeProvider? time = null)
    {
        _ownerId = ownerId;
        _changes = changes;
        _feeds = feeds;
        _credentials = credentials;
        _time = time ?? TimeProvider.System;
        feeds.DigestSource = ReadDigest;
    }

    /// <summary>Whether a save's job attempt still holds its lease. A save throws when this returns false.</summary>
    public Func<NewsRefreshFence, bool> LeaseHeld { get; set; } = _ => true;

    /// <summary>Thrown by the next save instead of saving, such as a transient database failure.</summary>
    public Exception? NextSaveFailure { get; set; }

    /// <summary>Each save that committed, in order.</summary>
    public IReadOnlyList<(NewsRefreshFence Fence, Guid Id, NewsRefreshSave Save)> Saves
    {
        get
        {
            lock (_gate)
                return [.. _saves];
        }
    }

    /// <summary>Records that an execution already saved the feed, as a crashed attempt leaves it.</summary>
    public void SeedRefreshed(Guid id, Guid executionId, Guid jobId, int changed, string? error = null, bool errorIsTransient = false)
    {
        lock (_gate)
            _states[id] = new(executionId, jobId, changed, error, errorIsTransient);
    }

    public Task<NewsRefreshState?> ReadAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_feeds.Find(id) is not ({ IsPaused: false } feed, var revision))
            return Task.FromResult<NewsRefreshState?>(null);
        NewsRefreshState saved;
        lock (_gate)
            saved = _states.GetValueOrDefault(id) ?? new(null, null, 0, null, false);
        return Task.FromResult<NewsRefreshState?>(saved with
        {
            CredentialRevision = revision,
            FeedSignInRequired = feed.FeedSignInRequired,
            FeedAccess = _credentials.View(id, NewsCredentialUse.Feed),
            ArticleAccess = _credentials.View(id, NewsCredentialUse.Article)
        });
    }

    public Task<NewsRefreshOutcome?> RefreshLocalAsync(NewsRefreshFence fence, Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireOwner(fence);
        return Task.FromResult<NewsRefreshOutcome?>(null);
    }

    public Task<NewsRefreshOutcome?> SaveAsync(NewsRefreshFence fence, Guid id, NewsRefreshSave save, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireOwner(fence);
        if (NextSaveFailure is { } failure)
        {
            NextSaveFailure = null;
            throw failure;
        }
        if (_feeds.Find(id) is not ({ IsPaused: false, FeedSignInRequired: false } feed, var revision)
            || revision != (save.Access?.Revision ?? Guid.Empty))
        {
            return Task.FromResult<NewsRefreshOutcome?>(null);
        }
        if (!LeaseHeld(fence))
            throw new OperationCanceledException("The news refresh was cancelled or lost its lease.", ct);

        var access = save.Access;
        int changed;
        lock (_gate)
        {
            changed = save.Error is null
                ? SaveEntries(id, feed.Title, save.Items ?? [], save.Articles ?? new Dictionary<string, SourceArticle>(),
                    access is { FeedOrigin: not null } or { FromInternalFeed: true })
                : 0;
            _states[id] = new(fence.ExecutionId, fence.JobId, changed, save.Error, save.ErrorIsTransient);
            _saves.Add((fence, id, save));
        }
        _feeds.Refreshed(id, save.Error, save.Error is null ? _time.GetUtcNow() : null);
        if (access is { FeedSignInRequired: true })
        {
            _feeds.RequireSignIn(id);
            _credentials.Expire(id, NewsCredentialUse.Feed, access.FeedOrigin);
            ResetArticles(id, null);
        }
        if (access?.ExpiredArticleOrigin is { } expired)
        {
            _credentials.Expire(id, NewsCredentialUse.Article, expired);
            ResetArticles(id, expired);
        }
        _changes.Publish(_ownerId, ChangeTopic.News);
        if (access is { FeedSignInRequired: true } or { ExpiredArticleOrigin: not null })
            _changes.Publish(_ownerId, ChangeTopic.FeedSources);
        return Task.FromResult<NewsRefreshOutcome?>(new(changed, save.Error, save.ErrorIsTransient));
    }

    public Task<IReadOnlyCollection<NewsArticleCandidate>> ReadCandidatesAsync(Guid subscription,
        IReadOnlyCollection<FeedItem>? items, Func<string?, bool> usesPublisherExcerpt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_feeds.Find(subscription) is not ({ IsPaused: false }, _))
            return Task.FromResult<IReadOnlyCollection<NewsArticleCandidate>>([]);
        var candidates = new Dictionary<string, NewsArticleCandidate>();
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            foreach (var ((id, key), entry) in _entries)
            {
                if (id == subscription && (entry.Article is null || entry.RetryAtUtc <= now) && candidates.Count < ArticlesPerFeedRefresh)
                    candidates[key] = new(key, entry.Item.Url, entry.Item.Excerpt);
            }
            foreach (var item in items ?? [])
            {
                if (candidates.ContainsKey(item.Key) || (candidates.Count < ArticlesPerFeedRefresh
                    && (!_entries.TryGetValue((subscription, item.Key), out var stored) || stored.Item.Url != item.Url
                        || stored.Article is null)))
                {
                    candidates[item.Key] = new(item.Key, item.Url, item.Excerpt);
                }
            }
        }
        return Task.FromResult<IReadOnlyCollection<NewsArticleCandidate>>(candidates.Values);
    }

    private int SaveEntries(Guid id, string feedTitle, IReadOnlyCollection<FeedItem> items,
        IReadOnlyDictionary<string, SourceArticle> articles, bool privateFeed)
    {
        var changed = new HashSet<string>();
        foreach (var item in items)
        {
            if (_entries.TryGetValue((id, item.Key), out var stored) && stored.Item == item && (!privateFeed || stored.FromPrivateFeed))
                continue;
            var keep = stored is not null && stored.Item.Url == item.Url;
            _entries[(id, item.Key)] = new(item, feedTitle, keep ? stored!.Article : null, privateFeed || stored?.FromPrivateFeed == true,
                keep ? stored!.RetryAtUtc : null);
            changed.Add(item.Key);
        }
        foreach (var (key, article) in articles)
        {
            if (_entries.TryGetValue((id, key), out var stored))
            {
                if (stored.Article?.Availability != article.Availability || stored.Article?.Reason != article.Reason)
                    changed.Add(key);
                _entries[(id, key)] = stored with
                {
                    Article = article, RetryAtUtc = article.Retryable ? _time.GetUtcNow().AddHours(1) : null
                };
            }
        }
        return changed.Count;
    }

    // Like the real store, a rejected sign-in returns the affected saved articles to the feed excerpt.
    private void ResetArticles(Guid id, string? origin)
    {
        lock (_gate)
        {
            foreach (var ((subscription, key), entry) in _entries.ToArray())
            {
                if (subscription != id || (origin is not null && entry.Article?.CredentialOrigin != origin
                    && entry.Item.Url?.StartsWith(origin + "/", StringComparison.Ordinal) != true))
                {
                    continue;
                }
                var availability = entry.Item.Excerpt is not null ? ArticleAvailability.FeedExcerptOnly : ArticleAvailability.Unavailable;
                _entries[(subscription, key)] = entry with
                {
                    Article = (entry.Article ?? new(availability, ExpiredExcerptReason, null)) with
                    {
                        Availability = availability, Reason = ExpiredExcerptReason, Article = null, Retryable = false
                    },
                    RetryAtUtc = null
                };
            }
        }
    }

    private IReadOnlyList<NewsDigestEntry> ReadDigest()
    {
        lock (_gate)
            return [.. _entries.Select(pair => new NewsDigestEntry(pair.Key.Subscription, pair.Key.Key, pair.Value.Item.Title,
                pair.Value.FeedTitle, pair.Value.Item.Url, pair.Value.Item.Excerpt, pair.Value.Article?.Availability,
                pair.Value.Article?.Reason, pair.Value.Article?.CredentialOrigin, pair.Value.FromPrivateFeed))];
    }

    private void RequireOwner(NewsRefreshFence fence)
    {
        if (fence.OwnerId != _ownerId)
            throw new UnauthorizedAccessException("A job lease can only be used by its own user.");
    }
}
