using TayOs.Services.News;

namespace TayOs.Data;

internal sealed class NewsCredential : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public Guid SubscriptionId { get; set; }
    public NewsCredentialUse Use { get; set; }
    public required string Origin { get; set; }
    public NewsCredentialStatus Status { get; set; }
    public byte[]? ProtectedCredential { get; set; }
    public bool AllowRemoteArticleText { get; set; }
}
