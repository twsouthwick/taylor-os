namespace TayOs.Data;

/// <summary>
/// A local mailbox reference. Hosted connections use a generated opaque ID as the alias;
/// provider identity and encrypted tokens live separately in the connected account.
/// </summary>
public sealed class MailboxAccount
{
    public Guid OwnerId { get; set; }

    /// <summary>The mailbox alias; unique within its owner.</summary>
    public string Alias { get; set; } = default!;

    public string Provider { get; set; } = "personal";

    public string? DisplayName { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset? LastUsedAtUtc { get; set; }

    /// <summary>
    /// Whether this is the user's current explicit mailbox choice. At most one account is ever
    /// selected at a time (enforced by a partial unique index) - selection is never implicitly
    /// restored, only ever set by an explicit user action.
    /// </summary>
    public bool IsSelected { get; set; }
}

