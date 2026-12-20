namespace TayOs.Data;

/// <summary>
/// One owner's connection, by its alias. Jobs, cleanup, Inbox data and plugin tables point at it. Hosted connections use a
/// generated opaque ID as the alias; provider identity and encrypted tokens live separately in the connected account.
/// </summary>
public sealed class AccountConnection : IOwnedEntity
{
    public Guid OwnerId { get; set; }

    /// <summary>The connection alias; unique within its owner.</summary>
    public string Alias { get; set; } = default!;

    public string Provider { get; set; } = "personal";

    public string? DisplayName { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset? LastUsedAtUtc { get; set; }

    /// <summary>
    /// Whether this is the user's current explicit mailbox choice. At most one connection is ever selected at a time
    /// (enforced by a partial unique index); selection is never implicitly restored, only set by an explicit user action.
    /// </summary>
    public bool IsSelected { get; set; }
}
