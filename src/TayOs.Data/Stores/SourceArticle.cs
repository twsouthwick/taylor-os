namespace TayOs.Services;

internal sealed record ReadableArticle(string Title, string Text, string? Author, DateTimeOffset? PublishedAtUtc);

internal sealed record SourceArticle(ArticleAvailability Availability, string Reason, ReadableArticle? Article,
    bool Retryable = false, string? CredentialOrigin = null, bool FromPrivateFeed = false, string? PublisherId = null)
{
    internal string? SummaryInput(string? excerpt) =>
        FromPrivateFeed ? null : CredentialOrigin is null ? Article?.Text ?? excerpt : excerpt;
}
