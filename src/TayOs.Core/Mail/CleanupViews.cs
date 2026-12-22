namespace TayOs.Mail;

public enum CleanupPlanStatus { Prepared, Confirmed, Applying, Applied, Expired }

/// <summary>Where a plan's items came from. Both go through the same review, confirmation and Apply.</summary>
public enum CleanupPlanSource
{
    /// <summary>Classified mail Copilot suggested archiving or deleting (BuildCleanupPreview).</summary>
    Suggestions,

    /// <summary>A plan the owner steered by chatting with an agent (AgenticCleanupTurn).</summary>
    Agent,

    /// <summary>A preview of the user's selection from an Inbox briefing.</summary>
    Briefing
}

public sealed record CleanupPlanView(Guid Id, string MailboxAlias, CleanupPlanStatus Status, DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc, string Digest, int Omitted, IReadOnlyList<CleanupGroupView> Groups)
{
    public int Included => Groups.Where(g => !g.Excluded).Sum(g => g.Count);
    public CleanupPlanSource Source { get; init; }

    /// <summary>Included groups whose one-click unsubscribe the owner approved.</summary>
    public int UnsubscribeSelected => Groups.Count(g => !g.Excluded && g.Unsubscribe is { Selected: true });
}

public sealed record CleanupGroupView(string Key, string Sender, string Subject, string DestinationId, int Count, bool Excluded,
    int Moved, int Skipped, int Failed, int Unknown, string MatchReason = "")
{
    public string? SourceFolderName { get; init; }
    /// <summary>The group's one-click unsubscribe, or null when the group isn't a candidate (it isn't deleted mail).</summary>
    public CleanupUnsubscribeView? Unsubscribe { get; init; }
}

/// <summary>
/// The outcome of an approved one-click unsubscribe. <see cref="Attempting"/> means unknown: the request may have been sent
/// but no definitive result was recorded. A sent request is never replayed.
/// </summary>
public enum CleanupUnsubscribeOutcome { Attempting, Succeeded, Skipped, Blocked, Failed }

/// <summary>
/// One group's verified one-click unsubscribe. <paramref name="Domain"/> is the DKIM signing domain, set only when
/// <paramref name="Status"/> is <see cref="OneClickUnsubscribeStatus.Available"/>. The endpoint itself is never exposed.
/// </summary>
public sealed record CleanupUnsubscribeView(OneClickUnsubscribeStatus Status, string? Domain, bool Selected,
    CleanupUnsubscribeOutcome? Outcome);

public sealed record SenderPreferenceView(string SenderKey, bool KeepAlways, bool Learned, int Approved, int Declined);

/// <summary>A saved cleanup rule. A null mailbox means it applies to every mailbox of the owner.</summary>
public sealed record CleanupInstructionView(Guid Id, string? MailboxAlias, string Name, string Text, DateTimeOffset CreatedAtUtc);

public enum CleanupInstructionSaveResult { Saved, Invalid, MailboxNotFound, LimitReached }

/// <summary>
/// The current owner's cleanup previews and sender preferences. Previews are built and applied by jobs; these calls only
/// change what a preview includes and which senders are kept.
/// </summary>
public interface ICleanupPlans
{
    Task<CleanupPlanView?> GetLatestAsync(string alias, CancellationToken ct);
    Task<CleanupPlanView?> GetAsync(Guid planId, CancellationToken ct);
    Task<CleanupPlanView?> SetBriefingGroupSelectedAsync(string alias, Guid planId, string groupKey, bool selected, CancellationToken ct);

    /// <summary>
    /// Approves or withdraws a group's verified one-click unsubscribe in a prepared, unexpired preview. The selection is
    /// part of the digest the owner confirms. Returns null when the preview or group can't be changed.
    /// </summary>
    Task<CleanupPlanView?> SetUnsubscribeSelectedAsync(string alias, Guid planId, string groupKey, bool selected, CancellationToken ct);
    Task<CleanupPlanView?> ExcludeGroupAsync(Guid planId, string groupKey, bool keepSender, CancellationToken ct);
    Task<bool> KeepSenderAsync(string alias, string messageId, CancellationToken ct);
    Task<IReadOnlyList<SenderPreferenceView>> ListPreferencesAsync(string alias, CancellationToken ct);
    Task<bool> ForgetSenderAsync(string alias, string senderKey, CancellationToken ct);
    Task<int> ResetPreferencesAsync(string alias, CancellationToken ct);
}

/// <summary>The current owner's saved plain-language cleanup instructions.</summary>
public interface ICleanupInstructions
{
    Task<IReadOnlyList<CleanupInstructionView>> ListAsync(string alias, CancellationToken ct);
    Task<(CleanupInstructionSaveResult Result, CleanupInstructionView? Instruction)> SaveAsync(string? alias, string name,
        string text, CancellationToken ct);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct);
}

public static class CleanupDestinations
{
    public static string Label(string destinationId, string? sourceFolderName) =>
        destinationId == GmailCleanupDestination.Archive && sourceFolderName is not null ? "Remove label" : Label(destinationId);

    /// <summary>What moving a message to the destination does, for display.</summary>
    public static string Label(string destinationId) => destinationId switch
    {
        OutlookCleanupDestination.Archive => "Move to Archive",
        OutlookCleanupDestination.DeletedItems => "Move to Deleted Items",
        GmailCleanupDestination.Archive => "Archive (remove Inbox label)",
        GmailCleanupDestination.Trash => "Move to Trash",
        _ => "Unknown destination"
    };
}
