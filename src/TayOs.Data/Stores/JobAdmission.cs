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
    internal static string RequestKey(string requestId) => $"request:{requestId}";

    internal static string RetryKey(Guid jobId) => $"retry:{jobId:N}";

    internal static TabWorkRequest ScheduledNewsRefresh(long slot, DateTimeOffset dueBefore) =>
        new($"scheduled-news:{slot}", NewsRefreshRequest.Source, NewsRefreshRequest.Title, Kind: NewsJobKinds.RefreshNews)
        {
            ScheduledNewsDueBeforeUtc = dueBefore
        };

    /// <summary>
    /// Checks that the request names a connection exactly when its kind uses one. Owner-wide jobs
    /// (News refresh and digest, and kinds registered with <see cref="JobConnection.None"/>) must not name one.
    /// Other kinds, including unregistered ones, need one.
    /// </summary>
    internal static void RequireConnectionRules(TabWorkRequest request, string? alias, JobConnection? connection = null)
    {
        if (request.Kind == NewsJobKinds.RefreshNews && alias is not null)
        {
            throw new InvalidOperationException("News refresh does not use a mailbox connection.");
        }

        if (request.Kind == NewsJobKinds.DigestNews && alias is not null)
        {
            throw new InvalidOperationException("The News digest does not use a mailbox connection.");
        }

        var ownerWide = connection == JobConnection.None || request.Kind.IsAnyOf(JobKind.AnalyzeDashboard, NewsJobKinds.RefreshNews,
            NewsJobKinds.DigestNews);
        if (alias is null && !ownerWide)
        {
            throw new InvalidOperationException("Select a connection before queueing this job.");
        }

        if (alias is not null && connection == JobConnection.None)
        {
            throw new InvalidOperationException("This job covers every connection; don't select one.");
        }
    }

}
