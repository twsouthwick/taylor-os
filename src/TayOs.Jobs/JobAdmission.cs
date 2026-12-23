using TayOs.Models;

namespace TayOs.Jobs;

/// <summary>
/// Queue admission rules that don't need the database: request shape, connection rules and idempotency keys. Each kind's
/// lane, coalescing and confirmation key come from its <see cref="JobRegistration"/>. <see cref="JobQueue"/>
/// applies them under the owner lock, next to the checks that read owner data (connection ownership, previews, briefings
/// and Inbox messages).
/// </summary>
internal static class JobAdmission
{
    internal static string RequestKey(string requestId) => $"request:{requestId}";

    internal static string RetryKey(Guid jobId) => $"retry:{jobId:N}";

    /// <summary>
    /// Checks that the request names a connection as its kind's registration says. Owner-wide kinds, registered with
    /// <see cref="JobConnection.None"/>, must not name one. Kinds registered with <see cref="JobConnection.Optional"/> may.
    /// Other kinds, including unregistered ones, need one.
    /// </summary>
    internal static void RequireConnectionRules(TabWorkRequest request, string? alias, JobRegistration? registration = null)
    {
        var connection = registration?.Connection ?? JobConnection.Required;
        if (alias is null && connection == JobConnection.Required)
        {
            throw new InvalidOperationException("Select a connection before queueing this job.");
        }

        if (alias is not null && connection == JobConnection.None)
        {
            throw new InvalidOperationException(registration?.ConnectionNotUsedMessage
                ?? "This job covers every connection; don't select one.");
        }
    }
}
