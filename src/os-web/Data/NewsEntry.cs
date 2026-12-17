namespace TayOs.Data;

internal sealed class NewsEntry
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
}
