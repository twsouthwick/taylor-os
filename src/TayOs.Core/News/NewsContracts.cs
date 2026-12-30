using TayOs.Models;

namespace TayOs.Services.News;

public enum ImportDisposition { New, Duplicate, Rejected }

public sealed record ImportRow(int Entry, string? Url, string? Group, ImportDisposition Disposition, string Reason,
    ValidatedFeed? Feed = null);

public sealed record NewsImportPreview(Guid OwnerId, IReadOnlyList<ImportRow> Rows);

public interface INewsSubscriptionStore
{
    const int MaxOpmlBytes = 1024 * 1024;

    Task<IReadOnlyList<NewsSubscriptionView>> ListAsync(CancellationToken ct = default);

    /// <summary>Whether the owner follows any feed or OPML list, including paused feeds and feeds that need sign-in.</summary>
    Task<bool> HasSourcesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<NewsDigestEntry>> ReadDigestAsync(CancellationToken ct);
    Task<Guid?> AddAsync(string url, CancellationToken ct = default);
    Task<NewsImportPreview> PreviewAsync(Stream opml, CancellationToken ct = default);
    Task<Guid[]> ConfirmAsync(NewsImportPreview preview, CancellationToken ct = default);
    Task<NewsEditResult> EditAsync(Guid id, uint version, string title, string? group,
        bool paused, CancellationToken ct = default);
    Task<bool> RemoveAsync(Guid id, CancellationToken ct = default);

    /// <summary>OPML lists the owner follows by URL.</summary>
    Task<IReadOnlyList<NewsOpmlListView>> ListOpmlAsync(CancellationToken ct = default);

    /// <summary>Checks and follows an OPML list by URL. Its feeds are added when news next refreshes.</summary>
    /// <returns>False when the owner already follows the list.</returns>
    Task<bool> FollowOpmlAsync(string url, CancellationToken ct = default);

    /// <summary>Unfollows the list and the feeds it added. Saved stories are kept.</summary>
    Task<bool> UnfollowOpmlAsync(Guid id, CancellationToken ct = default);
}

/// <summary>
/// The registered feed source helpers, for the add-source UI. Resolving only finds candidates; nothing is followed until
/// the owner previews one and follows it with <see cref="INewsSubscriptionStore.AddAsync"/>.
/// </summary>
public interface INewsSourceHelpers
{
    /// <summary>The helpers in display order. Empty when none are registered.</summary>
    IReadOnlyList<NewsSourceHelperView> Helpers { get; }

    /// <summary>Resolves owner input with a helper. Candidates whose address isn't allowed carry a problem instead.</summary>
    /// <exception cref="FeedInputException">The input is invalid, the helper failed or no feed was found.</exception>
    Task<IReadOnlyList<NewsSourceCandidateView>> ResolveAsync(string helperId, string input, CancellationToken ct);

    /// <summary>Validates a candidate feed through the unsaved-preview feed chain, without saving it.</summary>
    /// <exception cref="FeedInputException">The address is blocked or isn't a readable feed.</exception>
    Task<NewsFeedPreview> PreviewAsync(string url, CancellationToken ct);
}

public sealed record NewsSourceHelperView(string Id, string Title, string Prompt, string? Placeholder);

/// <param name="Url">The normalized feed address, or null when <paramref name="Problem"/> says why it can't be used.</param>
public sealed record NewsSourceCandidateView(string Label, string? Url, string? Problem = null);

/// <param name="Url">The address to follow: the candidate, or its permanent-redirect target.</param>
public sealed record NewsFeedPreview(string Url, string Title, string? SiteUrl, bool AlreadyFollowed);

/// <summary>
/// Finds the owners whose News is due for a scheduled refresh. It reads across owners, so it runs outside any owner's
/// scope and returns only owner IDs; the job queue rechecks each owner under that owner's lock.
/// </summary>
public interface INewsRefreshDueOwners
{
    /// <summary>
    /// Owners with an active feed that doesn't need sign-in, or a followed OPML list, and no News refresh queued, running
    /// or finished after <paramref name="dueBefore"/>.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListAsync(DateTimeOffset dueBefore, CancellationToken ct);
}

public interface INewsCredentialSettings
{
    Task<IReadOnlyList<NewsCredentialView>> ListAsync(CancellationToken ct);
    Task<Guid?> SaveAsync(Guid? subscription, NewsCredentialUse use, string target,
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

    Task<IReadOnlyList<NewsPublisherView>> ListAsync(CancellationToken ct);

    /// <exception cref="FeedInputException">The entry is invalid or duplicates a listed publisher; the message says why.</exception>
    Task AddAsync(NewsPublisherInput input, CancellationToken ct);

    /// <exception cref="FeedInputException">The entry is invalid, configured or already removed; the message says why.</exception>
    Task UpdateAsync(string publisherId, NewsPublisherInput input, CancellationToken ct);

    /// <summary>Removes an owner-added publisher.</summary>
    /// <returns>False when it was already removed.</returns>
    Task<bool> RemoveAsync(string publisherId, CancellationToken ct);
}
