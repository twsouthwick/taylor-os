namespace TayOs.Data;

internal sealed class NewsOpmlList : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Url { get; set; }
    public required string Title { get; set; }
    public DateTimeOffset? LastSuccessfulSyncAtUtc { get; set; }
    public string? SyncError { get; set; }
    public string? ValidatorUrl { get; set; }
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public string? DocumentHash { get; set; }
}
