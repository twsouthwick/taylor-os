namespace TayOs.Mail;

/// <summary>
/// The owner's last good Messages digest. A refresh replaces it only after its output passes validation, so a refresh
/// that is running or fails leaves it visible. <see cref="Topics"/> is protected JSON of topic titles and thread keys.
/// </summary>
internal sealed class MessageDigestRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }

    /// <summary>The job that produced this digest. A replay of the same job overwrites it rather than adding another.</summary>
    public Guid JobId { get; set; }
    public string Model { get; set; } = null!;
    public string PromptVersion { get; set; } = null!;
    public DateTimeOffset GeneratedAtUtc { get; set; }
    public string Topics { get; set; } = null!;

    /// <summary>Qualifying threads left out because the digest sends at most a bounded number to Copilot.</summary>
    public int OmittedThreads { get; set; }
}

/// <summary>
/// One thread's generated summary in the owner's digest. <see cref="ContentHash"/> covers what was sent for the thread,
/// so an unchanged thread keeps its summary instead of being summarized again with the same model and prompt version.
/// <see cref="Subject"/> and <see cref="Summary"/> are protected.
/// </summary>
internal sealed class MessageDigestThreadRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string ThreadKey { get; set; } = null!;

    /// <summary>The thread's owner-scoped connection alias; removing the connection removes its summaries.</summary>
    public string ConnectionAlias { get; set; } = null!;
    public string ContentHash { get; set; } = null!;
    public string Model { get; set; } = null!;
    public string PromptVersion { get; set; } = null!;
    public string Subject { get; set; } = null!;
    public string Summary { get; set; } = null!;
    public bool NeedsYou { get; set; }
    public DateTimeOffset LatestActivityUtc { get; set; }
    public DateTimeOffset SummarizedAtUtc { get; set; }
}

/// <summary>
/// One generated action item from a thread in the owner's digest (#167). It goes with its thread, so a refresh that
/// drops the thread or removing its connection removes it. <see cref="Action"/> is protected. <see cref="ItemKey"/> is
/// a hash of the thread key and the normalized action, so the same suggestion keeps its key across refreshes.
/// </summary>
internal sealed class MessageActionItemRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string ItemKey { get; set; } = null!;
    public string ThreadKey { get; set; } = null!;
    public string Action { get; set; } = null!;

    /// <summary>Who the action is asked of: <c>me</c>, <c>other</c> or <c>unknown</c>.</summary>
    public string AskedOf { get; set; } = null!;

    /// <summary>Set only when the thread's messages state a due date.</summary>
    public DateOnly? DueDate { get; set; }

    /// <summary>The item's position in its thread's validated reply.</summary>
    public int Ordinal { get; set; }
}

/// <summary>
/// Whether the owner marked an action item done or dismissed. It's Taylor OS state only, keyed by the item's stable key
/// rather than the item row, so it survives refreshes that regenerate the item. An open item has no row.
/// </summary>
internal sealed class MessageActionItemStateRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string ItemKey { get; set; } = null!;

    /// <summary><c>done</c> or <c>dismissed</c>.</summary>
    public string State { get; set; } = null!;
    public DateTimeOffset UpdatedAtUtc { get; set; }

    /// <summary>
    /// When a refresh first left the item out, or null while it's in the digest. The mark is forgotten once the item has
    /// been missing for the retention period, so an item that comes back sooner keeps its mark.
    /// </summary>
    public DateTimeOffset? MissingSinceUtc { get; set; }
}
