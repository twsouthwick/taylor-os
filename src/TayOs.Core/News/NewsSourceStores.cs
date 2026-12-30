using TayOs.Models;

namespace TayOs.Services.News;

/// <summary>A followed web feed, as the owner's feed chain binds it.</summary>
/// <param name="FeedCredentialOrigin">The origin of the feed's saved sign-in, if it has one.</param>
public sealed record NewsFollowedFeed(Guid Id, string FeedUrl, string Title, Guid CredentialRevision, bool FeedSignInRequired,
    bool IsPaused, string? FeedCredentialOrigin = null);

/// <summary>A followed OPML list, as the owner's feed chain binds it.</summary>
public sealed record NewsFollowedList(Guid Id, string Url, string Title);

/// <summary>A validated feed to follow directly, and the group to file it under.</summary>
public sealed record NewsFeedToFollow(ValidatedFeed Feed, string? Group);

/// <summary>A feed whose saved sign-in the feed chain needs, bound to the revision and origin it was saved for.</summary>
public sealed record NewsFeedCredentialRequest(Guid SubscriptionId, Guid CredentialRevision, string Origin);

/// <summary>
/// The current owner's followed web feeds. Provider-contributed local sources aren't stored here; callers pass the IDs
/// they're authorized to see. Each committed change publishes <see cref="ChangeTopic.FeedSources"/> for the owner.
/// </summary>
public interface INewsFeedStore
{
    /// <summary>Followed feeds by group, title and ID, including the saved local sources in <paramref name="localIds"/>.</summary>
    Task<IReadOnlyList<NewsSubscriptionView>> ListAsync(IReadOnlyCollection<Guid> localIds, CancellationToken ct);

    /// <summary>Whether the owner follows any web feed, paused or not.</summary>
    Task<bool> AnyAsync(CancellationToken ct);

    /// <summary>The newest saved entries of web feeds and of the local sources in <paramref name="localIds"/>.</summary>
    Task<IReadOnlyList<NewsDigestEntry>> ReadDigestAsync(IReadOnlyCollection<Guid> localIds, CancellationToken ct);

    /// <summary>Which of these canonical feed URLs the owner already follows, directly or through a list.</summary>
    Task<IReadOnlySet<string>> ExistingAsync(IReadOnlyCollection<string> urls, CancellationToken ct);

    /// <summary>
    /// Follows the feeds that aren't followed yet and returns their new IDs. Concurrent calls for the same owner are
    /// serialized, so a URL is never followed twice.
    /// </summary>
    Task<IReadOnlyList<Guid>> InsertAsync(IReadOnlyList<NewsFeedToFollow> feeds, CancellationToken ct);

    /// <summary>
    /// Renames, regroups, pauses or resumes a web feed if it's still at <paramref name="version"/>. Pausing or resuming
    /// it changes its credential revision, so access captured before the change isn't reused.
    /// </summary>
    Task<NewsEditResult> EditAsync(Guid id, uint version, string title, string? group, bool paused, CancellationToken ct);

    /// <summary>Unfollows a feed the owner followed directly. A list's feeds leave only with the list.</summary>
    Task<bool> RemoveAsync(Guid id, CancellationToken ct);

    /// <summary>Every followed web feed, by ID, for the feed chain to bind.</summary>
    Task<IReadOnlyList<NewsFollowedFeed>> ListFollowedAsync(CancellationToken ct);

    /// <summary>Whether the feed is still active, needs no sign-in and is at <paramref name="credentialRevision"/>.</summary>
    Task<bool> CanReadAsync(Guid id, Guid credentialRevision, CancellationToken ct);
}

/// <summary>
/// The current owner's followed OPML lists. Each committed change publishes <see cref="ChangeTopic.FeedSources"/> for
/// the owner.
/// </summary>
public interface INewsOpmlListStore
{
    Task<IReadOnlyList<NewsOpmlListView>> ListAsync(CancellationToken ct);

    Task<bool> AnyAsync(CancellationToken ct);

    /// <summary>Whether the owner follows a list at this canonical URL.</summary>
    Task<bool> ExistsAsync(string url, CancellationToken ct);

    /// <summary>Follows the list unless one at the same URL is already followed.</summary>
    Task<bool> InsertAsync(string url, string title, CancellationToken ct);

    /// <summary>Unfollows the list and the feeds it added. Saved digest entries are kept.</summary>
    Task<bool> RemoveAsync(Guid id, CancellationToken ct);

    /// <summary>Every followed list, by ID, for the feed chain to bind.</summary>
    Task<IReadOnlyList<NewsFollowedList>> ListFollowedAsync(CancellationToken ct);

    /// <summary>Whether the owner still follows the list.</summary>
    Task<bool> IsActiveAsync(Guid id, CancellationToken ct);
}

/// <summary>
/// Reads the current owner's saved News sign-ins for fetching. A sign-in is returned only while it's connected for the
/// source's current revision and origin; anything else means the source needs sign-in.
/// </summary>
public interface INewsFetchCredentials : INewsCredentialReader
{
    /// <summary>The connected feed sign-ins of these sources, read together. Unusable ones are left out.</summary>
    Task<IReadOnlyDictionary<Guid, NewsCredentialInput>> ReadFeedCredentialsAsync(
        IReadOnlyCollection<NewsFeedCredentialRequest> sources, CancellationToken ct);

    Task<NewsCredentialInput?> ReadForFetchAsync(Guid subscription, Guid revision, NewsCredentialUse use, string origin,
        CancellationToken ct);

    /// <summary>Whether the sign-in is still connected for this revision and origin, checked before each request.</summary>
    Task<bool> IsCurrentAsync(Guid subscription, Guid revision, NewsCredentialUse use, string origin, CancellationToken ct);
}

/// <summary>A publisher the owner added to their supported sign-in list. Its values are already validated.</summary>
/// <param name="NavigationOrigins">Other HTTPS sign-in origins, such as an identity provider, excluding <paramref name="Origin"/>.</param>
public sealed record NewsPublisherEntry(string Id, string Name, string Origin, string SignInUrl,
    IReadOnlyList<string> NavigationOrigins);

public enum NewsPublisherChange { Saved, Missing, DuplicateOrigin, Limit }

/// <summary>The current owner's added publishers. Callers validate entries before saving them.</summary>
public interface INewsPublisherEntries
{
    Task<IReadOnlyList<NewsPublisherEntry>> ListAsync(CancellationToken ct);
    Task<NewsPublisherChange> AddAsync(NewsPublisherEntry entry, CancellationToken ct);
    Task<NewsPublisherChange> UpdateAsync(NewsPublisherEntry entry, CancellationToken ct);
    Task<bool> RemoveAsync(string publisherId, CancellationToken ct);
}
