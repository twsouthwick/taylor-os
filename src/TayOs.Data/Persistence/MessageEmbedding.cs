using Pgvector;

namespace TayOs.Data;

internal sealed class MessageEmbedding : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string MailboxAlias { get; set; } = null!;
    public string ProviderMessageId { get; set; } = null!;
    public string Model { get; set; } = null!;
    public int Dimensions { get; set; }
    public int ContentVersion { get; set; }
    public Vector Vector { get; set; } = null!;
}
