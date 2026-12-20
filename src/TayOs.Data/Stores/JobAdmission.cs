using TayOs.Models;

namespace TayOs.Services;

/// <summary>
/// Queue admission rules that don't need the database: request shape, connection rules and idempotency keys. Each kind's
/// lane, coalescing and confirmation key come from its <see cref="JobRegistration"/>. <see cref="PostgresJobQueue"/>
/// applies them under the owner lock, next to the checks that read owner data (connection ownership, previews, briefings
/// and Inbox messages).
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

    internal static TabWorkRequest ScheduledNewsRefresh(long slot, DateTimeOffset dueBefore) =>
        new($"scheduled-news:{slot}", NewsRefreshRequest.Source, NewsRefreshRequest.Title, Kind: NewsJobKinds.RefreshNews)
        {
            ScheduledNewsDueBeforeUtc = dueBefore
        };

    /// <summary>
    /// Checks a cleanup chat and that the request names a connection exactly when its kind uses one. Owner-wide jobs
    /// (News refresh and both digests, and kinds registered with <see cref="JobConnection.None"/>) must not name one.
    /// Other kinds, including unregistered ones, need one.
    /// </summary>
    internal static void RequireConnectionRules(TabWorkRequest request, string? alias, JobConnection? connection = null)
    {
        if ((request.Kind == MailJobKinds.AgenticCleanupTurn) != (request.CleanupChat is not null)
            || request.CleanupChat is { IsValid: false })
        {
            throw new InvalidOperationException(
                $"Ask for cleanup in at most {CleanupChatTurn.MaxMessageLength} characters, with at most {CleanupChatTurn.MaxHistory} earlier requests.");
        }

        if (request.Kind == NewsJobKinds.RefreshNews && alias is not null)
        {
            throw new InvalidOperationException("News refresh does not use a mailbox connection.");
        }

        if (request.Kind == MailJobKinds.DigestMessages && alias is not null)
        {
            throw new InvalidOperationException("The Messages digest covers every connection; don't select one.");
        }

        if (request.Kind == NewsJobKinds.DigestNews && alias is not null)
        {
            throw new InvalidOperationException("The News digest does not use a mailbox connection.");
        }

        var ownerWide = connection == JobConnection.None || request.Kind.IsAnyOf(JobKind.AnalyzeDashboard, NewsJobKinds.RefreshNews,
            MailJobKinds.DigestMessages, NewsJobKinds.DigestNews);
        if (alias is null && !ownerWide)
        {
            throw new InvalidOperationException("Select a connection before queueing this job.");
        }

        if (alias is not null && connection == JobConnection.None)
        {
            throw new InvalidOperationException("This job covers every connection; don't select one.");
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
}
