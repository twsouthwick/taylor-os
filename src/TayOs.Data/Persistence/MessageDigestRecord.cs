namespace TayOs.Data;

/// <summary>
/// The owner's last good Messages digest. A refresh replaces it only after its output passes validation, so a refresh
/// that is running or fails leaves it visible. <see cref="Topics"/> is protected JSON of topic titles and thread keys.
/// </summary>
internal sealed class MessageDigestRecord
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
internal sealed class MessageDigestThreadRecord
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
