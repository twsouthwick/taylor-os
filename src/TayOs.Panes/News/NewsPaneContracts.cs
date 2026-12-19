using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

public enum ImportDisposition { New, Duplicate, Rejected }

public sealed record ImportRow(int Entry, string? Url, string? Group, ImportDisposition Disposition, string Reason,
    ValidatedFeed? Feed = null);

public sealed record NewsImportPreview(Guid OwnerId, IReadOnlyList<ImportRow> Rows);

public interface INewsSubscriptionStore
{
    const int MaxOpmlBytes = 1024 * 1024;

    Task<List<NewsSubscriptionView>> ListAsync(Guid owner, CancellationToken ct = default);
    Task<List<NewsDigestEntry>> ReadDigestAsync(Guid owner, CancellationToken ct);
    Task<bool> AddAsync(Guid owner, string url, CancellationToken ct = default);
    Task<NewsImportPreview> PreviewAsync(Guid owner, Stream opml, CancellationToken ct = default);
    Task<int> ConfirmAsync(Guid owner, NewsImportPreview preview, CancellationToken ct = default);
    Task<NewsEditResult> EditAsync(Guid owner, Guid id, uint version, string title, string? group,
        bool paused, CancellationToken ct = default);
    Task<bool> RemoveAsync(Guid owner, Guid id, CancellationToken ct = default);

    /// <summary>OPML lists the owner follows by URL.</summary>
    Task<List<NewsOpmlListView>> ListOpmlAsync(Guid owner, CancellationToken ct = default);

    /// <summary>Checks and follows an OPML list by URL. Its feeds are added when news next refreshes.</summary>
    /// <returns>False when the owner already follows the list.</returns>
    Task<bool> FollowOpmlAsync(Guid owner, string url, CancellationToken ct = default);

    /// <summary>Unfollows the list and the feeds it added. Saved stories are kept.</summary>
    Task<bool> UnfollowOpmlAsync(Guid owner, Guid id, CancellationToken ct = default);
}

public interface INewsCredentialSettings
{
    Task<List<NewsCredentialView>> ListAsync(Guid owner, CancellationToken ct);
    Task<bool> SaveAsync(Guid owner, Guid? subscription, NewsCredentialUse use, string target,
        NewsCredentialInput input, CancellationToken ct);
    Task<bool> RevokeAsync(Guid owner, Guid subscription, NewsCredentialUse use, CancellationToken ct);
    Task<bool> SetConsentAsync(Guid owner, Guid subscription, string origin, bool allow, CancellationToken ct);
}

public interface INewsGroupedDigestReader
{
    Task<NewsGroupedDigest?> ReadLatestAsync(Guid owner, CancellationToken ct);
}

/// <summary>The owner's saved topic and source boosts and mutes for What matters. They never change feed refresh.</summary>
public interface INewsPreferenceSettings
{
    Task<IReadOnlyList<NewsPreference>> ListAsync(Guid owner, CancellationToken ct);

    /// <summary>Boosts or mutes a topic or source, or clears it when <paramref name="weight"/> is null.</summary>
    /// <returns>False when the owner already has the maximum number of preferences.</returns>
    /// <exception cref="ArgumentException">The value isn't a usable topic or publisher host.</exception>
    Task<bool> SetAsync(Guid owner, NewsPreferenceKind kind, string value, NewsPreferenceWeight? weight, CancellationToken ct);

    /// <summary>Removes every News preference the owner has saved.</summary>
    Task ResetAsync(Guid owner, CancellationToken ct);
}

/// <summary>
/// Signs the owner in to a supported publisher in a separate, isolated browser window. The owner completes every
/// step, including MFA; Taylor OS only saves the resulting session, encrypted for this owner and publisher.
/// The owner can also add, edit and remove their own supported publishers; configured publishers are read-only.
/// </summary>
public interface INewsPublisherSignIn
{
    /// <summary>Whether the owner can add publishers to their supported list in this host.</summary>
    bool CanAddPublishers => false;

    Task<List<NewsPublisherView>> ListAsync(Guid owner, CancellationToken ct);

    /// <exception cref="FeedInputException">The entry is invalid or duplicates a listed publisher; the message says why.</exception>
    Task AddAsync(Guid owner, NewsPublisherInput input, CancellationToken ct);

    /// <exception cref="FeedInputException">The entry is invalid, configured or already removed; the message says why.</exception>
    Task UpdateAsync(Guid owner, string publisherId, NewsPublisherInput input, CancellationToken ct);

    /// <summary>Removes an owner-added publisher and deletes the owner's saved session for it.</summary>
    /// <returns>False when it was already removed.</returns>
    Task<bool> RemoveAsync(Guid owner, string publisherId, CancellationToken ct);

    Task StartAsync(Guid owner, string publisherId, CancellationToken ct);
    Task FinishAsync(Guid owner, string publisherId, CancellationToken ct);
    Task CancelAsync(Guid owner, string publisherId, CancellationToken ct);
    Task<bool> SignOutAsync(Guid owner, string publisherId, CancellationToken ct);
    Task<bool> SetConsentAsync(Guid owner, string publisherId, bool allow, CancellationToken ct);
}
