using TayOs.Feeds;
using TayOs.Models;

namespace TayOs.Services.News;

/// <summary>What a followed list's sync starts from.</summary>
/// <param name="EntryUrls">The listed URLs the list's feeds were added from.</param>
/// <param name="FollowedUrls">Every feed URL the owner follows, directly or through any list.</param>
/// <param name="MemberFeedUrls">The feed URLs this list added.</param>
public sealed record NewsOpmlSyncState(IReadOnlySet<string> EntryUrls, IReadOnlySet<string> FollowedUrls,
    IReadOnlySet<string> MemberFeedUrls);

/// <summary>A feed the list names that isn't followed yet, validated and ready to add.</summary>
public sealed record NewsOpmlAddition(string EntryUrl, ValidatedFeed Feed, string? Group);

/// <summary>
/// The outcome of reading a followed list. <see cref="EntryUrls"/> is every usable URL the list names; feeds the
/// list added earlier and no longer names are unfollowed. <see cref="Pending"/> counts entries that couldn't be
/// checked this time; they're retried next refresh and never cause a removal.
/// </summary>
/// <param name="Reconcile">False when the list was unchanged, so its feeds stay as they are.</param>
public sealed record NewsOpmlSyncResult(IFeedStateUpdate? StateUpdate, string? Title,
    IReadOnlyCollection<string> EntryUrls, IReadOnlyCollection<NewsOpmlAddition> Additions, int Pending,
    bool Reconcile = true)
{
    /// <summary>A list the server reported unchanged, keeping only its new validators.</summary>
    public static NewsOpmlSyncResult Unchanged(IFeedStateUpdate? update) =>
        new(update, null, [], [], 0, Reconcile: false);
}

/// <summary>One owner's followed lists as a refresh syncs them.</summary>
public interface INewsOpmlSyncStore
{
    /// <summary>Whether the owner still follows the list.</summary>
    Task<bool> IsActiveAsync(Guid id, CancellationToken ct);

    /// <summary>The list's sync state, or null when the owner doesn't follow it.</summary>
    Task<NewsOpmlSyncState?> ReadForSyncAsync(Guid id, CancellationToken ct);

    /// <summary>Records a failed read on the list and changes no feeds. Returns no feed IDs.</summary>
    /// <exception cref="OperationCanceledException">The fence's job attempt no longer holds its lease.</exception>
    Task<Guid[]> FailAsync(NewsRefreshFence fence, Guid id, string error, CancellationToken ct);

    /// <summary>
    /// Saves a read: follows its additions under the list, moves a feed whose listed URL now redirects to it, and,
    /// when nothing is pending, unfollows feeds the list no longer names. Returns the IDs of the feeds the list then
    /// follows, or none when the owner no longer follows it.
    /// </summary>
    /// <exception cref="OperationCanceledException">The fence's job attempt no longer holds its lease.</exception>
    Task<Guid[]> SaveAsync(NewsRefreshFence fence, Guid id, NewsOpmlSyncResult result, CancellationToken ct);
}
