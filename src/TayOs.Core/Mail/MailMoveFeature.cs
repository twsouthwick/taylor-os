using System.Net;
using TayOs.Accounts;

namespace TayOs.Mail;

/// <summary>
/// Moves one confirmed message for cleanup in one provider's mailbox. It is the only provider write Taylor OS makes: an
/// Outlook move to Archive or Deleted Items, or a Gmail archive (remove the INBOX label) or move to Trash. It never sends,
/// and never permanently deletes. Each provider registers its writer keyed by its provider ID, and its
/// <see cref="IMailMoveFeature"/> uses it.
/// </summary>
public interface IMailboxCleanupWriter
{
    Task<CleanupWriteResult?> MoveAsync(HttpClient client, string accessToken, string messageId, string? sourceFolderId,
        string destinationId, Func<CancellationToken, Task<bool>> reauthorize, CancellationToken ct);
}

public sealed class MailMoveFeature(IAccountFeatureContext context, IMailboxCleanupWriter writer) : IMailMoveFeature
{
    public Task<CleanupWriteResult?> MoveAsync(string messageId, string destinationId,
        Func<bool, CancellationToken, Task<bool>> authorize, CancellationToken ct) =>
        MoveAsync(messageId, null, destinationId, authorize, ct);

    public async Task<CleanupWriteResult?> MoveAsync(string messageId, string? sourceFolderId, string destinationId,
        Func<bool, CancellationToken, Task<bool>> authorize, CancellationToken ct)
    {
        var token = await context.Tokens.GetAsync(ct);
        if (!await authorize(false, ct))
        {
            return null;
        }
        var result = await writer.MoveAsync(context.Http, token, messageId, sourceFolderId, destinationId, ReauthorizeAsync, ct);
        if (result == CleanupWriteResult.ReconnectRequired && context.Tokens.CanRetryRejected)
        {
            // A rejected token made no change, so one retry with a refreshed token is safe once the caller rechecks.
            token = await context.Tokens.RefreshAsync(ct);
            if (!await authorize(true, ct))
            {
                return null;
            }
            result = await writer.MoveAsync(context.Http, token, messageId, sourceFolderId, destinationId, ReauthorizeAsync, ct);
        }
        return result;

        // A provider preflight can take time. Recheck the already-started attempt immediately before a write.
        Task<bool> ReauthorizeAsync(CancellationToken ct) => authorize(true, ct);
    }
}

public static class MailMoveHttp
{
    // Moved means a 2xx response. The response is buffered within the client's timeout and size limit.
    public static async Task<(CleanupWriteResult Result, string Body)> SendAsync(Func<Task<HttpResponseMessage>> send,
        CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await send();
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // The request may have reached the provider, so the move is neither confirmed nor safe to retry.
            return (CleanupWriteResult.Unknown, "");
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(ct);
            if (status is >= 200 and <= 299)
            {
                return (CleanupWriteResult.Moved, body);
            }
            return (response.StatusCode switch
            {
                HttpStatusCode.NotFound => CleanupWriteResult.NotFound,
                HttpStatusCode.TooManyRequests => CleanupWriteResult.Throttled,
                HttpStatusCode.Forbidden when body.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase) => CleanupWriteResult.Throttled,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => CleanupWriteResult.ReconnectRequired,
                // A timeout or server error may have reached the mailbox backend, so the outcome is unknown.
                HttpStatusCode.NotImplemented => CleanupWriteResult.Failed,
                HttpStatusCode.RequestTimeout => CleanupWriteResult.Unknown,
                _ when status >= 500 => CleanupWriteResult.Unknown,
                _ => CleanupWriteResult.Failed
            }, "");
        }
    }

    public static void ValidateMessageId(string messageId)
    {
        if (string.IsNullOrEmpty(messageId) || messageId.Length > 512)
        {
            throw new ArgumentException("A provider message ID is required.", nameof(messageId));
        }
    }

    public static void ValidateSourceFolderId(string? sourceFolderId)
    {
        if (sourceFolderId is { Length: 0 or > 512 })
        {
            throw new ArgumentException("The expected source folder ID is invalid.", nameof(sourceFolderId));
        }
    }

    public static ArgumentOutOfRangeException NotAllowed(string destinationId) =>
        new(nameof(destinationId), "Cleanup can only archive or move mail to Deleted Items or Trash.");
}
