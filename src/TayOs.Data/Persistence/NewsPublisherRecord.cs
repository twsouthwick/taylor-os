namespace TayOs.Data;

/// <summary>A publisher an owner added to their supported sign-in list at runtime. Configured publishers aren't stored.</summary>
internal sealed class NewsPublisherRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string PublisherId { get; set; }
    public required string Name { get; set; }
    public required string Origin { get; set; }
    public required string SignInUrl { get; set; }
    /// <summary>Other HTTPS sign-in origins, such as an identity provider, excluding <see cref="Origin"/>.</summary>
    public string[] NavigationOrigins { get; set; } = [];
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
