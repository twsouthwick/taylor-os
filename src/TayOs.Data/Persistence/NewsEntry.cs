using TayOs.Services;

namespace TayOs.Data;

internal sealed class NewsEntry : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public Guid SubscriptionId { get; set; }
    public required string Key { get; set; }
    public required string ContentHash { get; set; }
    public required string FeedTitle { get; set; }
    public required string Title { get; set; }
    public string? Url { get; set; }
    public string? Excerpt { get; set; }
    public DateTimeOffset? PublishedAtUtc { get; set; }
    public DateTimeOffset FirstSeenAtUtc { get; set; }
    public ArticleAvailability? ArticleStatus { get; set; }
    public string? ArticleReason { get; set; }
    public string? ArticleText { get; set; }
    public string? ArticleTitle { get; set; }
    public string? ArticleAuthor { get; set; }
    public DateTimeOffset? ArticlePublishedAtUtc { get; set; }
    public DateTimeOffset? ArticleRetryAtUtc { get; set; }
    public string? ArticleCredentialOrigin { get; set; }
    /// <summary>The supported publisher whose signed-in session retrieved the article, if any.</summary>
    public string? ArticlePublisherId { get; set; }
    public bool FromPrivateFeed { get; set; }

    internal SourceArticle ReadArticle() => new(
        ArticleStatus ?? (Excerpt is null ? ArticleAvailability.Unavailable : ArticleAvailability.FeedExcerptOnly),
        ArticleReason ?? "The article has not been checked yet.",
        ArticleText is not null ? new ReadableArticle(ArticleTitle ?? Title, ArticleText, ArticleAuthor, ArticlePublishedAtUtc) : null,
        Retryable: ArticleRetryAtUtc is not null, CredentialOrigin: ArticleCredentialOrigin, FromPrivateFeed: FromPrivateFeed,
        PublisherId: ArticlePublisherId);
}
