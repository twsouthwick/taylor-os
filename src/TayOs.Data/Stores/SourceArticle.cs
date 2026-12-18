namespace TayOs.Services;

internal sealed record ReadableArticle(string Title, string Text, string? Author, DateTimeOffset? PublishedAtUtc);

/// <summary>
/// The owner's publisher session a supported-publisher article was read under: its revision, or null if the owner had no
/// connected session. A result is only saved if that is still the publisher's session when it is persisted.
/// </summary>
internal sealed record PublisherSessionFence(string PublisherId, Guid? Revision);

internal sealed record SourceArticle(ArticleAvailability Availability, string Reason, ReadableArticle? Article,
    bool Retryable = false, string? CredentialOrigin = null, bool FromPrivateFeed = false, string? PublisherId = null,
    PublisherSessionFence? Fence = null)
{
    internal string? SummaryInput(string? excerpt) =>
        FromPrivateFeed ? null : CredentialOrigin is null ? Article?.Text ?? excerpt : excerpt;
}
