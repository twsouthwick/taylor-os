namespace TayOs.Data;

/// <summary>
/// A mailbox alias the owner knows about (e.g. because they selected or previously used it).
/// This table never stores credentials or tokens - those remain in the OS-protected MSAL token
/// cache (see <see cref="TayOs.Services.MailboxAuthService"/>) - only the non-secret identity of
/// the account.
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

