using TayOs.Models;

namespace TayOs.Services.News;

public enum ImportDisposition { New, Duplicate, Rejected }

public sealed record ImportRow(int Entry, string? Url, string? Group, ImportDisposition Disposition, string Reason,
    ValidatedFeed? Feed = null);

public sealed record NewsImportPreview(Guid OwnerId, IReadOnlyList<ImportRow> Rows);

public interface INewsSubscriptionStore
{
    const int MaxOpmlBytes = 1024 * 1024;

    Task<List<NewsSubscriptionView>> ListAsync(CancellationToken ct = default);
    Task<List<NewsDigestEntry>> ReadDigestAsync(CancellationToken ct);
    Task<bool> AddAsync(string url, CancellationToken ct = default);
    Task<NewsImportPreview> PreviewAsync(Stream opml, CancellationToken ct = default);
    Task<int> ConfirmAsync(NewsImportPreview preview, CancellationToken ct = default);
    Task<NewsEditResult> EditAsync(Guid id, uint version, string title, string? group,
        bool paused, CancellationToken ct = default);
    Task<bool> RemoveAsync(Guid id, CancellationToken ct = default);

    /// <summary>OPML lists the owner follows by URL.</summary>
    Task<List<NewsOpmlListView>> ListOpmlAsync(CancellationToken ct = default);

    /// <summary>Checks and follows an OPML list by URL. Its feeds are added when news next refreshes.</summary>
    /// <returns>False when the owner already follows the list.</returns>
    Task<bool> FollowOpmlAsync(string url, CancellationToken ct = default);

    /// <summary>Unfollows the list and the feeds it added. Saved stories are kept.</summary>
    Task<bool> UnfollowOpmlAsync(Guid id, CancellationToken ct = default);
}

public interface INewsCredentialSettings
{
    Task<List<NewsCredentialView>> ListAsync(CancellationToken ct);
    Task<bool> SaveAsync(Guid? subscription, NewsCredentialUse use, string target,
        NewsCredentialInput input, CancellationToken ct);
    Task<bool> RevokeAsync(Guid subscription, NewsCredentialUse use, CancellationToken ct);
    Task<bool> SetConsentAsync(Guid subscription, string origin, bool allow, CancellationToken ct);
}

public interface INewsGroupedDigestReader
{
    Task<NewsGroupedDigest?> ReadLatestAsync(CancellationToken ct);
}


/// <summary>The owner's saved topic and source boosts and mutes for What matters. They never change feed refresh.</summary>
public interface INewsPreferenceSettings
{
    Task<IReadOnlyList<NewsPreference>> ListAsync(CancellationToken ct);

    /// <summary>Boosts or mutes a topic or source, or clears it when <paramref name="weight"/> is null.</summary>
    /// <returns>False when the owner already has the maximum number of preferences.</returns>
    /// <exception cref="ArgumentException">The value isn't a usable topic or publisher host.</exception>
    Task<bool> SetAsync(NewsPreferenceKind kind, string value, NewsPreferenceWeight? weight, CancellationToken ct);

    /// <summary>Removes every News preference the owner has saved.</summary>
    Task ResetAsync(CancellationToken ct);
}

/// <summary>
/// The owner's supported publishers. The owner can add, edit and remove their own; configured publishers are read-only.
/// Taylor OS doesn't sign in to publishers, so the digest uses feed excerpts for their articles.
/// </summary>
public interface INewsPublisherSettings
{
    /// <summary>Whether the owner can add publishers to their supported list in this host.</summary>
    bool CanAddPublishers => false;

    Task<List<NewsPublisherView>> ListAsync(CancellationToken ct);

    /// <exception cref="FeedInputException">The entry is invalid or duplicates a listed publisher; the message says why.</exception>
    Task AddAsync(NewsPublisherInput input, CancellationToken ct);

    /// <exception cref="FeedInputException">The entry is invalid, configured or already removed; the message says why.</exception>
    Task UpdateAsync(string publisherId, NewsPublisherInput input, CancellationToken ct);

    /// <summary>Removes an owner-added publisher.</summary>
    /// <returns>False when it was already removed.</returns>
    Task<bool> RemoveAsync(string publisherId, CancellationToken ct);
}

/// <summary>A public feed an agent may read, as the owner sees it in the source picker.</summary>
public sealed record NewsAgentFeed(Guid Id, string Title);

/// <summary>A saved story from a public feed. Its fields are untrusted publisher data.</summary>
public sealed record NewsAgentExcerpt(string Key, string Title, string? Excerpt, DateTimeOffset Timestamp, string? Url);

/// <summary>
/// The current owner's feeds agents may read: active feeds that need neither sign-in nor a feed credential. Stories that
/// came from a private feed are never returned.
/// </summary>
public interface INewsAgentFeeds
{
    /// <summary>The readable feeds that have refreshed at least once, to offer as agent sources.</summary>
    Task<IReadOnlyList<NewsAgentFeed>> ListAsync(CancellationToken ct);

    /// <summary>The feed's access revision, or null when agents may not read it.</summary>
    Task<Guid?> ReadRevisionAsync(Guid feed, CancellationToken ct);

    Task<IReadOnlyList<NewsAgentExcerpt>> ReadExcerptsAsync(Guid feed, int limit, CancellationToken ct);
}
