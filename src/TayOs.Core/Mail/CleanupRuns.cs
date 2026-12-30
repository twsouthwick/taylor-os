namespace TayOs.Mail;

/// <summary>The job attempt whose lease must still be held when a cleanup step reads or saves.</summary>
public readonly record struct CleanupLease(Guid OwnerId, Guid JobId, Guid? Token);

/// <summary>
/// Turns on meaning-based grouping and neighbour protection for a preview. <paramref name="Threshold"/> is the cosine
/// similarity at or above which mail counts as similar. Without options a preview uses exact patterns only.
/// </summary>
public sealed record SemanticCleanupOptions(string Model, double Threshold)
{
    public double MaxDistance => 1 - Threshold;
}

/// <summary>One group of an agent's cleanup proposal: what to do with which of the owner's messages, and why.</summary>
public sealed record CleanupProposalGroup(MailSuggestion Action, string Reason, IReadOnlyList<string> MessageIds);

/// <summary>
/// One eligible message read for a cleanup plan. Sender and subject are untrusted provider text, and
/// <paramref name="Suggestion"/> is the classifier's.
/// </summary>
public sealed record CleanupCandidate(string MessageId, int ContentVersion, string SenderKey, string Sender, string Subject,
    DateTimeOffset ReceivedAtUtc, MailSuggestion? Suggestion = null, string? FolderId = null, string? FolderName = null);

/// <summary>
/// Eligible mail read for a new plan, oldest first, with the provider's cleanup destinations. <paramref name="Total"/>
/// counts every match, including any past the read limit. <paramref name="Vectors"/> holds each message's saved vector of
/// its current content for the semantic model, when there is one.
/// </summary>
public sealed record CleanupCandidates(MailCleanupFeature Cleanup, int Total, IReadOnlyList<CleanupCandidate> Messages,
    IReadOnlyDictionary<string, float[]>? Vectors = null);

/// <summary>
/// One row of a planned preview. <paramref name="Similarity"/> is set when the row joined its group by meaning, and
/// <paramref name="Reason"/> is an agent's reason for its group.
/// </summary>
public sealed record CleanupDraftItem(string MessageId, int ContentVersion, MailSuggestion Action, string DestinationId,
    string GroupKey, string? SourceFolderId, string? Reason = null, double? Similarity = null);

/// <summary>
/// A planned preview before it is saved. <paramref name="Omitted"/> counts eligible mail left for a later preview, and
/// <paramref name="Dropped"/> counts messages an agent named that the plan can't include.
/// </summary>
public sealed record CleanupDraft(CleanupPlanSource Source, IReadOnlyList<CleanupDraftItem> Items, int Omitted = 0,
    int Dropped = 0);

public enum CleanupBuildResult { Saved, ConnectionChanged, CleanupNotEnabled, CancelRequested, LeaseLost, BriefingChanged }

public enum CleanupStartResult { Started, NotConfirmed, ConnectionChanged, CancelRequested, LeaseLost, Skipped }

/// <summary>One message's apply outcome. <see cref="Attempting"/> means unknown: the write may have been sent.</summary>
public enum CleanupItemOutcome { Attempting, Moved, Skipped, Failed }

/// <summary>
/// One message an ApplyCleanupPlan job may move after revalidation. <paramref name="UnsubscribeSelected"/> marks the message
/// whose group's approved one-click unsubscribe is sent first.
/// </summary>
public sealed record CleanupApplyItem(string MessageId, string DestinationId, string GroupKey, bool UnsubscribeSelected,
    string? SourceFolderId, MailCleanupCacheEffect CacheEffect)
{
    public bool ChangesFolderMembership => SourceFolderId is not null || CacheEffect == MailCleanupCacheEffect.RemoveAll;
}

public sealed record CleanupApplyStart(CleanupStartResult Result, Guid PlanId = default, string Provider = "",
    Guid GrantRevision = default, IReadOnlyList<CleanupApplyItem>? Items = null, int Skipped = 0);

/// <summary>Raised when the connection or job changed while a preview checked one-click unsubscribe.</summary>
public sealed class UnsubscribeCheckStoppedException() : Exception("The preview's connection or job changed.");

/// <summary>
/// The current owner's cleanup previews as cleanup jobs build, check and apply them. Each step that leads to a provider
/// request rechecks the plan, its job's lease and the connection's grant, and reports a refusal through its result.
/// </summary>
public interface ICleanupPlanRuns
{
    /// <summary>
    /// Reads up to <paramref name="limit"/> of the mailbox's oldest mail the classifier suggested archiving or deleting.
    /// Needs you, handled and kept mail, and with semantic options mail close to a kept sender's learned vectors, is never
    /// read. Nothing is saved.
    /// </summary>
    Task<(CleanupBuildResult Result, CleanupCandidates? Candidates)> ReadCandidatesAsync(string alias, Guid grantRevision,
        SemanticCleanupOptions? semantic, int limit, CancellationToken ct);

    /// <summary>Reads which of <paramref name="messageIds"/> any cleanup plan may still include. Nothing is saved.</summary>
    Task<(CleanupBuildResult Result, CleanupCandidates? Candidates)> ReadEligibleAsync(string alias, Guid grantRevision,
        IReadOnlyCollection<string> messageIds, SemanticCleanupOptions? semantic, CancellationToken ct);

    /// <summary>
    /// Saves a planned preview while the grant, move access and lease still hold, and expires any older unconfirmed
    /// preview. Every row is rechecked first: a row is dropped and counted unless its message is still eligible at the same
    /// content version and folder, its destination is the provider's allowlisted one for its action, it matches its
    /// group's destination and folder, and the plan has room. A retried attempt returns the plan it already saved.
    /// </summary>
    Task<(CleanupBuildResult Result, CleanupPlanView? Plan, int Dropped)> SavePlanAsync(string alias, Guid planId,
        Guid grantRevision, CleanupLease lease, CleanupDraft draft, SemanticCleanupOptions? semantic, CancellationToken ct);

    /// <summary>
    /// Starts applying the plan <paramref name="applyJobId"/> confirmed, exactly once. Items that no longer qualify are
    /// recorded as skipped.
    /// </summary>
    Task<CleanupApplyStart> BeginApplyAsync(Guid applyJobId, CleanupLease lease, CancellationToken ct);

    /// <summary>
    /// Records that one provider write is about to start, while the lease, the confirmed grant and the message still
    /// qualify. <paramref name="retry"/> reauthorizes the same attempt after a rejected token.
    /// </summary>
    Task<CleanupStartResult> MarkAttemptingAsync(Guid planId, string messageId, CleanupLease lease, bool retry,
        CancellationToken ct);

    /// <summary>Records a provider write's outcome. Recorded even after cancellation, because the provider already acted.</summary>
    Task RecordOutcomeAsync(Guid planId, CleanupApplyItem item, CleanupItemOutcome outcome, string? reason, CancellationToken ct);

    /// <summary>Finishes the plan: anything never attempted is recorded as skipped with <paramref name="notAttemptedReason"/>.</summary>
    Task<CleanupPlanView?> FinishApplyAsync(Guid planId, string notAttemptedReason, CancellationToken ct);

    /// <summary>
    /// Records that a group's approved one-click unsubscribe is about to be sent and returns its endpoint. Each approval
    /// starts at most once; anything that fails a check is recorded as skipped.
    /// </summary>
    Task<(CleanupStartResult Result, Uri? Endpoint)> BeginUnsubscribeAsync(Guid planId, string messageId, CleanupLease lease,
        CancellationToken ct);

    /// <summary>Revalidates a started unsubscribe after its receipt checkpoint and immediately before it is sent.</summary>
    Task<(CleanupStartResult Result, Uri? Endpoint)> AuthorizeUnsubscribeSendAsync(Guid planId, string messageId,
        CleanupLease lease, CancellationToken ct);

    /// <summary>Records a started unsubscribe's outcome. A recorded result is never overwritten.</summary>
    Task RecordUnsubscribeOutcomeAsync(Guid planId, string messageId, CleanupUnsubscribeOutcome outcome, CancellationToken ct);

    /// <summary>The message checked for each group of deleted mail that hasn't been checked yet.</summary>
    Task<IReadOnlyList<OneClickUnsubscribeCandidate>> UnsubscribeCandidatesAsync(Guid planId, CancellationToken ct);

    /// <summary>
    /// Runs before each raw read of a check. Throws <see cref="UnsubscribeCheckStoppedException"/> when the grant changed,
    /// or <see cref="OperationCanceledException"/> when the lease was lost or the job cancelled.
    /// </summary>
    Task EnsureUnsubscribeCheckCurrentAsync(string alias, Guid grantRevision, CleanupLease lease, CancellationToken ct);

    /// <summary>
    /// Saves each checked group's result while the preview is still prepared and current. Nothing is selected. Returns null
    /// when the preview can no longer change.
    /// </summary>
    Task<CleanupPlanView?> SaveUnsubscribeChecksAsync(Guid planId, CleanupLease lease,
        IReadOnlyList<(OneClickUnsubscribeCandidate Candidate, OneClickUnsubscribeResult Result)> checks, CancellationToken ct);
}

/// <summary>
/// One message an agentic cleanup turn may see. Sender, subject and preview are untrusted provider text. Similarity is
/// set only for search results.
/// </summary>
public sealed record CleanupAgentMessage(string MessageId, string Sender, string Subject, DateTimeOffset ReceivedAtUtc,
    MailSuggestion? Suggestion, string Preview, double? Similarity = null);

/// <summary>How many eligible messages one sender has in the mailbox. Sender and subject are untrusted provider text.</summary>
public sealed record CleanupAgentSender(string SenderKey, string Sender, int Count, string LatestSubject,
    DateTimeOffset OldestAtUtc, DateTimeOffset NewestAtUtc);

/// <summary>
/// Narrows a group: <paramref name="Sender"/> is an address, or a domain starting with "@"; <paramref name="SubjectContains"/>
/// matches case-insensitively; <paramref name="ReceivedBefore"/> keeps older mail.
/// </summary>
public sealed record CleanupAgentFilter(string? Sender, string? SubjectContains, DateTimeOffset? ReceivedBefore);

public sealed record CleanupAgentPage(int Total, IReadOnlyList<CleanupAgentMessage> Messages);

/// <summary>
/// The read-only view of the current owner's mailbox that agentic cleanup tools use. Every read is scoped to the owner and
/// one connection, and returns only mail a cleanup plan may include: never mail that needs the owner, is handled or comes
/// from a kept sender. Nothing here writes, and full message bodies are never read.
/// </summary>
public interface ICleanupAgentMail
{
    Task<IReadOnlyList<CleanupAgentSender>> ListSendersAsync(string alias, SemanticCleanupOptions? semantic, int limit,
        CancellationToken ct);

    Task<CleanupAgentPage> ListGroupAsync(string alias, SemanticCleanupOptions? semantic, CleanupAgentFilter filter,
        int limit, CancellationToken ct);

    Task<IReadOnlyList<CleanupAgentMessage>> FindSimilarAsync(string alias, SemanticCleanupOptions? semantic,
        string messageId, int limit, CancellationToken ct);
}
