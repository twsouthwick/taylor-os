namespace TayOs.Mail;

/// <summary>
/// A plain-language cleanup rule the owner saved for agentic cleanup chats. With no <see cref="MailboxAlias"/> it applies
/// to every mailbox of the owner; otherwise only to that mailbox, and it cascades when the mailbox is removed. It's the
/// owner's own text, never mail content.
/// </summary>
internal sealed class CleanupInstruction : IOwnedEntity
{
    public const int MaxNameLength = 80;
    public const int MaxTextLength = 1000;
    public const int MaxPerScope = 20;

    public Guid OwnerId { get; set; }
    public Guid Id { get; set; }
    public string? MailboxAlias { get; set; }
    public string Name { get; set; } = null!;
    public string Text { get; set; } = null!;
    public DateTimeOffset CreatedAtUtc { get; set; }
}
