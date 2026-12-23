namespace TayOs.Data;

internal sealed class AppUser : IOwnedEntity
{
    public required Guid OwnerId { get; init; }
    public required string Issuer { get; init; }
    public required string Subject { get; init; }
    public string? Email { get; init; }
}
