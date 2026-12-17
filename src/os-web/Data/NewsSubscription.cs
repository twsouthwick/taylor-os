namespace TayOs.Data;

internal sealed class NewsSubscription
{
    public Guid OwnerId { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string FeedUrl { get; set; }
    public required string Title { get; set; }
    public string? SiteUrl { get; set; }
    public string? Group { get; set; }
    public bool IsPaused { get; set; }
    public DateTimeOffset? LastSuccessfulRefreshAtUtc { get; set; }
    public uint Version { get; set; }
}
