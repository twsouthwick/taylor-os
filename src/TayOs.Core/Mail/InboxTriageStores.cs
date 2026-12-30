using TayOs.Models;

namespace TayOs.Mail;

/// <summary>The job attempt whose lease must still be held when a triage step reads or saves.</summary>
public readonly record struct InboxTriageLease(Guid OwnerId, Guid JobId, Guid? Token);

/// <summary>The grant, consent and sweep a triage run started under; each step is fenced to all three.</summary>
public sealed record TriageAttempt(Guid Grant, Guid Consent, Guid Sweep);

/// <summary>One message's saved triage, bound to the grant and the fingerprint of the conversation it was made from.</summary>
public sealed record SavedTriage(Guid Grant, int Version, string Fingerprint, BriefingSection Section,
    string Summary, string Why, string[] Actions)
{
    public string? FolderId { get; init; }
    public string? FolderName { get; init; }
}

public sealed class InboxTriageSupersededException() : InvalidOperationException("Automatic triage consent or the mailbox connection changed.")
{
    public const string ErrorCode = "triage_superseded";
}

public sealed class InboxTriageChangedException() : InvalidOperationException("The Inbox changed during triage.");

public sealed class InboxTriageReconnectException() : InvalidOperationException("Reconnect the mailbox in Accounts before triaging it.");

/// <summary>
/// The current owner's automatic triage sweep, as a triage job reads and saves it. Every call rechecks consent, the grant
/// and the job lease, and throws <see cref="InboxTriageSupersededException"/> or <see cref="InboxTriageReconnectException"/>
/// when the attempt may no longer run.
/// </summary>
public interface IInboxTriageRunStore
{
    /// <summary>Starts or resumes the sweep for <paramref name="consent"/>, or returns null when nothing is pending.</summary>
    Task<TriageAttempt?> BeginAsync(InboxTriageLease lease, string alias, Guid consent, CancellationToken ct);

    /// <summary>Throws unless the attempt is still current; called before each provider read and Copilot dispatch.</summary>
    Task CheckAsync(InboxTriageLease lease, string alias, TriageAttempt attempt, CancellationToken ct);

    /// <summary>The next conversation after the sweep's last saved step, or null when the sweep has none left.</summary>
    Task<TriageThread?> ReadNextAsync(string alias, TriageAttempt attempt, CancellationToken ct);

    /// <summary>
    /// Saves one conversation's results, or the error that kept it from being updated, and advances the sweep past it.
    /// A null <paramref name="thread"/> completes the sweep. Throws <see cref="InboxTriageChangedException"/> when the
    /// conversation changed after it was read.
    /// </summary>
    Task SaveStepAsync(InboxTriageLease lease, string alias, TriageAttempt attempt, TriageThread? thread,
        IReadOnlyDictionary<string, SavedTriage>? results, string? error, CancellationToken ct);
}

/// <summary>A mailbox whose owner consented to automatic triage and whose latest sync hasn't been triaged yet.</summary>
public sealed record DueInboxTriage(Guid OwnerId, string Alias);

/// <summary>Lists every owner's mailboxes that are due for automatic triage. Admission rechecks consent per owner.</summary>
public interface IInboxTriageScheduleStore
{
    Task<IReadOnlyList<DueInboxTriage>> ReadDueAsync(CancellationToken ct);
}
