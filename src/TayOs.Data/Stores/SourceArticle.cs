namespace TayOs.Services;

internal enum ArticleAvailability
{
    FullArticle = 1,
    FeedExcerptOnly,
    SignInRequired,
    Unavailable
}

internal sealed record ReadableArticle(string Title, string Text, string? Author, DateTimeOffset? PublishedAtUtc);

internal sealed record SourceArticle(ArticleAvailability Availability, string Reason, ReadableArticle? Article,
    bool Retryable = false)
{
    internal string? SummaryInput(string? excerpt) => Article?.Text ?? excerpt;
}
