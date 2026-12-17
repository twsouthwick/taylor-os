namespace TayOs.Services;

internal sealed record ReadableArticle(string Title, string Text, string? Author, DateTimeOffset? PublishedAtUtc);

internal sealed record SourceArticle(ArticleAvailability Availability, string Reason, ReadableArticle? Article,
    bool Retryable = false)
{
    internal string? SummaryInput(string? excerpt) => Article?.Text ?? excerpt;
}
