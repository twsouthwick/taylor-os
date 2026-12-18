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
    public bool FeedSignInRequired { get; set; }
    public Guid CredentialRevision { get; set; }
    public DateTimeOffset? LastSuccessfulRefreshAtUtc { get; set; }
    public string? RefreshError { get; set; }
    public bool RefreshErrorIsTransient { get; set; }
    public string? ValidatorUrl { get; set; }
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public string? DocumentHash { get; set; }
    public Guid? LastRefreshExecutionId { get; set; }
    public Guid? LastRefreshJobId { get; set; }
    public int LastRefreshChangedEntries { get; set; }
    public uint Version { get; set; }
}
