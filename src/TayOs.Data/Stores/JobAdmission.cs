using TayOs.Models;

namespace TayOs.Services;

/// <summary>Which active job a new request is acknowledged as, instead of queueing another.</summary>
internal enum JobCoalescing
{
    /// <summary>Every request queues its own job.</summary>
    None,

    /// <summary>The owner's newest queued or running job of the same kind (one digest refresh at a time).</summary>
    SameKind,

    /// <summary>The owner's oldest queued or running job of the same kind on the same connection.</summary>
    SameKindAndConnection,

    /// <summary>The owner's active News refresh, or one that finished after the scheduler's due time.</summary>
    NewsRefresh
}

/// <summary>
/// Queue admission rules that don't need the database: request shape and connection rules, coalescing scope, lanes
/// and idempotency keys. <see cref="PostgresJobQueue"/> applies them under the owner lock, next to the checks that read
/// owner data (connection ownership, previews, briefings and Inbox messages).
/// </summary>
internal static class JobAdmission
{
    /// <summary>Matches the inbox_messages.ProviderMessageId column.</summary>
    internal const int MaxMessageIdLength = 512;

    internal static string RequestKey(string requestId) => $"request:{requestId}";

    internal static string RetryKey(Guid jobId) => $"retry:{jobId:N}";

    /// <summary>One apply job per confirmed cleanup preview.</summary>
    internal static string CleanupConfirmKey(Guid previewJobId) => $"confirm:{previewJobId:N}";

    /// <summary>One apply job per confirmed calendar preview.</summary>
    internal static string CalendarConfirmKey(Guid previewJobId) => $"calendar-confirm:{previewJobId:N}";

    internal static string FirstCalendarSyncRequestId(string alias, Guid revision) => $"calendar-first-sync:{alias}:{revision:N}";

    internal static TabWorkRequest FirstCalendarSync(string alias, Guid revision) =>
        new(FirstCalendarSyncRequestId(alias, revision), "Today", "Initial calendar refresh",
            Kind: JobKind.SyncCalendar, ConnectionAlias: alias)
        {
            FirstCalendarSyncRevision = revision
        };

    internal static TabWorkRequest ScheduledNewsRefresh(long slot, DateTimeOffset dueBefore) =>
        new($"scheduled-news:{slot}", NewsRefreshRequest.Source, NewsRefreshRequest.Title, Kind: JobKind.RefreshNews)
        {
            ScheduledNewsDueBeforeUtc = dueBefore
        };

    /// <summary>
    /// Checks a cleanup chat and that the request names a connection exactly when its kind uses one. Owner-wide jobs
    /// (News refresh and both digests) must not name one.
    /// </summary>
    internal static void RequireConnectionRules(TabWorkRequest request, string? alias)
    {
        if ((request.Kind == JobKind.AgenticCleanupTurn) != (request.CleanupChat is not null)
            || request.CleanupChat is { IsValid: false })
        {
            throw new InvalidOperationException(
                $"Ask for cleanup in at most {CleanupChatTurn.MaxMessageLength} characters, with at most {CleanupChatTurn.MaxHistory} earlier requests.");
        }

        if (request.Kind == JobKind.RefreshNews && alias is not null)
        {
            throw new InvalidOperationException("News refresh does not use a mailbox connection.");
        }

        if (request.Kind == JobKind.DigestMessages && alias is not null)
        {
            throw new InvalidOperationException("The Messages digest covers every connection; don't select one.");
        }

        if (request.Kind == JobKind.DigestNews && alias is not null)
        {
            throw new InvalidOperationException("The News digest does not use a mailbox connection.");
        }

        if (alias is null && request.Kind is not (JobKind.AnalyzeDashboard or JobKind.RefreshNews or JobKind.DigestMessages or JobKind.DigestNews))
        {
            throw new InvalidOperationException("Select a connection before queueing this job.");
        }
    }

    internal static void ValidateCalendarChange(CalendarChangeRequest change)
    {
        _ = change.GetWindow();
        if (!Valid(change.Destination) || change.Source is { } source && !Valid(source)
            || change.Source == change.Destination || change.Source is null && change.RemoveMissing)
        {
            throw new CalendarChangeRejectedException("Select a destination and, for import, a different source calendar.");
        }

        static bool Valid(CalendarSelection? selection) =>
            selection is not null && !string.IsNullOrWhiteSpace(selection.Connection) && selection.Connection.Length <= 120
            && !string.IsNullOrWhiteSpace(selection.CalendarId) && selection.CalendarId.Length <= 1024;
    }

    /// <summary>
    /// A request for an active digest, calendar refresh, Inbox sync or triage, or News refresh is acknowledged as the
    /// job already doing that work, so a manual request and the scheduler's don't both run.
    /// </summary>
    internal static JobCoalescing Coalescing(JobKind kind) => kind switch
    {
        JobKind.DigestMessages or JobKind.DigestNews => JobCoalescing.SameKind,
        JobKind.SyncCalendar or JobKind.SyncInbox or JobKind.TriageInbox => JobCoalescing.SameKindAndConnection,
        JobKind.RefreshNews => JobCoalescing.NewsRefresh,
        _ => JobCoalescing.None
    };

    /// <summary>
    /// The owner's jobs in one lane run in queue order. Owner-wide News and Messages work has its own lanes; everything
    /// else runs in its connection's lane.
    /// </summary>
    internal static string Lane(JobKind kind, string? alias) => kind switch
    {
        JobKind.RefreshNews or JobKind.DigestNews => ":news",
        JobKind.DigestMessages => ":messages",
        _ => alias ?? ""
    };
}
