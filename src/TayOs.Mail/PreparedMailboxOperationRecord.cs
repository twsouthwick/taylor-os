namespace TayOs.Mail;

/// <summary>
/// Owner-scoped storage for a prepared mailbox operation. Persists the single-use preview
/// and its expiration across app restarts.
/// </summary>
internal sealed class PreparedMailboxOperationRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }

    public string OperationId { get; set; } = default!;

    public MailboxOperationType Type { get; set; }

    public string MailboxAlias { get; set; } = default!;

    public string Folder { get; set; } = default!;

    public List<string> MessageIds { get; set; } = new();

    public string? DestinationFolderId { get; set; }

    public string? TargetFolderId { get; set; }

    public DateTimeOffset ExpiresAtUtc { get; set; }

    public string Summary { get; set; } = default!;

    public PreparedOperationStatus Status { get; set; } = PreparedOperationStatus.Prepared;

    public DateTimeOffset CreatedAtUtc { get; set; }

    /// <summary>
    /// The hosted connection's grant revision when the operation was prepared, or null for a
    /// mailbox without a hosted connection. Reconnect changes the revision, voiding the preview.
    /// </summary>
    public Guid? ConnectionRevision { get; set; }
}
