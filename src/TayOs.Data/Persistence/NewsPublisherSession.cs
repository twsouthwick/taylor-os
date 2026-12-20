using TayOs.Services.News;

namespace TayOs.Data;

/// <summary>An owner's signed-in browser session for one supported publisher. The cookies are protected per owner and publisher.</summary>
internal sealed class NewsPublisherSession : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string PublisherId { get; set; }
    public required string Origin { get; set; }
    public NewsCredentialStatus Status { get; set; }
    public byte[]? ProtectedState { get; set; }
    public Guid Revision { get; set; }
    public DateTimeOffset? ExpiresAtUtc { get; set; }
    public bool AllowRemoteArticleText { get; set; }
}
