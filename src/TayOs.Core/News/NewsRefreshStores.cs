using TayOs.Feeds;

namespace TayOs.Services.News;

/// <summary>
/// Fences a refresh write to one job attempt: it commits only while that attempt still holds the owner's job lease.
/// </summary>
/// <param name="ExecutionId">The ID shared by a job and its retries. A feed already saved for it isn't saved again.</param>
public sealed record NewsRefreshFence(Guid OwnerId, Guid JobId, Guid? LeaseToken, Guid ExecutionId);

/// <summary>What a refresh saved for one feed, or the error it recorded.</summary>
public sealed record NewsRefreshOutcome(int Changed, string? Error, bool ErrorIsTransient);

/// <summary>An entry whose article page the refresh may read.</summary>
public sealed record NewsArticleCandidate(string Key, string? Url, string? Excerpt);

/// <summary>A followed web feed's saved refresh state.</summary>
/// <param name="LastRefreshExecutionId">The execution that last saved the feed, so a replayed attempt can reuse it.</param>
public sealed record NewsRefreshState(Guid? LastRefreshExecutionId, Guid? LastRefreshJobId, int LastRefreshChangedEntries,
    string? RefreshError, bool RefreshErrorIsTransient, Guid CredentialRevision = default,
    bool FeedSignInRequired = false, NewsCredentialView? FeedAccess = null, NewsCredentialView? ArticleAccess = null);

/// <summary>The credential state a refresh read the feed with, which its save is checked against.</summary>
/// <param name="Revision">The credential revision the feed was bound with. The save is skipped if it has changed.</param>
/// <param name="FeedOrigin">The feed sign-in's origin, whose entries are kept private.</param>
/// <param name="ExpiredArticleOrigin">An article sign-in the publisher rejected, which the save expires.</param>
public sealed record NewsRefreshAccess(Guid Revision, bool FeedSignInRequired, string? FeedOrigin,
    string? ExpiredArticleOrigin, bool FromInternalFeed = false);

/// <summary>An article page's readable text.</summary>
public sealed record ReadableArticle(string Title, string Text, string? Author, DateTimeOffset? PublishedAtUtc);

/// <summary>The result of reading an entry's article.</summary>
/// <param name="AccessDenied">The publisher asked for sign-in or a subscription. Not stored; the article uses the feed excerpt.</param>
public sealed record SourceArticle(ArticleAvailability Availability, string Reason, ReadableArticle? Article,
    bool Retryable = false, string? CredentialOrigin = null, bool FromPrivateFeed = false, bool AccessDenied = false);

/// <summary>One feed's refresh result to save.</summary>
/// <param name="StateUpdate">The feed provider's conditional-request state, saved with the entries.</param>
/// <param name="Items">The feed's entries, or null when it was unchanged or failed.</param>
/// <param name="Articles">Article results by entry key.</param>
public sealed record NewsRefreshSave(IFeedStateUpdate? StateUpdate, IReadOnlyCollection<FeedItem>? Items,
    IReadOnlyDictionary<string, SourceArticle>? Articles, string? Error, bool ErrorIsTransient, NewsRefreshAccess? Access = null);

/// <summary>One owner's saved News refresh state and entries.</summary>
public interface INewsRefreshStore
{
    /// <summary>The feed's refresh state, or null when it isn't an active web feed the owner follows.</summary>
    Task<NewsRefreshState?> ReadAsync(Guid id, CancellationToken ct);

    /// <summary>Reads and saves a source a provider contributes locally, or returns null when there's none.</summary>
    Task<NewsRefreshOutcome?> RefreshLocalAsync(NewsRefreshFence fence, Guid id, CancellationToken ct);

    /// <summary>
    /// Saves a feed's refresh. Returns null without saving when the feed was paused, needs sign-in, or its credential
    /// revision no longer matches <see cref="NewsRefreshAccess.Revision"/>.
    /// </summary>
    /// <exception cref="OperationCanceledException">The fence's job attempt no longer holds its lease.</exception>
    Task<NewsRefreshOutcome?> SaveAsync(NewsRefreshFence fence, Guid id, NewsRefreshSave save, CancellationToken ct);

    /// <summary>The entries whose articles this refresh should read, including new and changed <paramref name="items"/>.</summary>
    /// <param name="usesPublisherExcerpt">Whether an article URL's publisher policy limits it to the feed excerpt.</param>
    Task<IReadOnlyCollection<NewsArticleCandidate>> ReadCandidatesAsync(Guid subscription,
        IReadOnlyCollection<FeedItem>? items, Func<string?, bool> usesPublisherExcerpt, CancellationToken ct);
}
