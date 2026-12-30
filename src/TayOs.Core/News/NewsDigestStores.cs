using TayOs.Models;

namespace TayOs.Services.News;

/// <summary>A saved article the grouped digest may send to Copilot.</summary>
/// <param name="Text">The article text, or the feed excerpt when <paramref name="ExcerptOnly"/> is set.</param>
/// <param name="ExcerptOnly">Copilot sees only the feed excerpt, so the digest may only quote it.</param>
/// <param name="CoverageUtc">When the article was published, or else first seen.</param>
public sealed record NewsDigestCandidate(Uri Url, string Text, bool ExcerptOnly, DateTimeOffset CoverageUtc);

/// <summary>One owner's grouped-digest inputs and the latest saved digest.</summary>
public interface INewsGroupedDigestStore
{
    /// <summary>
    /// The owner's eligible saved articles covered from <paramref name="start"/> to <paramref name="end"/>, newest first
    /// and at most <paramref name="limit"/>. Paused, private, signed-out and <paramref name="excludedFeeds"/> sources are
    /// left out, and a signed-in article contributes only its feed excerpt.
    /// </summary>
    Task<IReadOnlyList<NewsDigestCandidate>> ReadInputsAsync(DateTimeOffset start, DateTimeOffset end,
        string[] excludedFeeds, int limit, CancellationToken ct);

    /// <summary>The latest completed digest, or null when there's none.</summary>
    Task<NewsGroupedDigest?> ReadLatestAsync(CancellationToken ct);
}
