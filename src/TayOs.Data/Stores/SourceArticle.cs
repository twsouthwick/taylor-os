namespace TayOs.Services;

internal sealed record ReadableArticle(string Title, string Text, string? Author, DateTimeOffset? PublishedAtUtc);

/// <param name="AccessDenied">The publisher asked for sign-in or a subscription. Not stored; the article uses the feed excerpt.</param>
internal sealed record SourceArticle(ArticleAvailability Availability, string Reason, ReadableArticle? Article,
    bool Retryable = false, string? CredentialOrigin = null, bool FromPrivateFeed = false, bool AccessDenied = false)
{
    internal string? SummaryInput(string? excerpt) =>
        FromPrivateFeed ? null : CredentialOrigin is null ? Article?.Text ?? excerpt : excerpt;
}
