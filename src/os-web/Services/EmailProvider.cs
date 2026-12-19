using System.Net;
using System.Text.Json;

namespace TayOs.Services;

internal sealed record EmailMailbox(Guid OwnerId, string ProviderAccountId);
// From and Body are untrusted provider text, read only by owner-scoped jobs such as Copilot mail work (#79).
internal sealed record EmailMessage(string Id, string Subject, string Folder, string From = "", string Body = "");

/// <summary>One Inbox message as read from a provider. All text is untrusted provider data.</summary>
internal sealed record InboxReadRequest(EmailMailbox Mailbox, string Provider, string AccessToken, string? Cursor,
    bool EntireInbox = false);

/// <summary>
/// One page of Inbox changes. <see cref="IsFullSnapshot"/> pages list every current message, so
/// messages missing from the whole snapshot were removed. Continue with <see cref="NextCursor"/>
/// while <see cref="HasMore"/> is true; only the cursor of the final page is a resumable cursor.
/// </summary>
internal sealed record InboxChanges(
    IReadOnlyList<InboxMessage> Upserts, IReadOnlyList<string> Removed, string NextCursor, bool HasMore, bool IsFullSnapshot);

internal enum EmailProviderFailure { ReconnectRequired, Throttled, Transient, CursorExpired, Incomplete }

internal sealed class EmailProviderException(EmailProviderFailure failure) : Exception(failure.ToString())
{
    public EmailProviderFailure Failure { get; } = failure;
    public string? InvalidTokenResponsePath { get; init; }
}

internal interface IEmailProvider
{
    Task<IReadOnlyList<EmailMessage>> ListMessagesAsync(EmailMailbox mailbox, CancellationToken ct);

    /// <summary>Reads Inbox changes. Implementations must only issue provider reads.</summary>
    Task<InboxChanges> ReadInboxChangesAsync(HttpClient client, InboxReadRequest request, CancellationToken ct);

    Task MoveMessageAsync(EmailMailbox mailbox, string messageId, string destinationFolder, CancellationToken ct);
}

// Mail reads for both providers. The OAuth exchange and user info belong to each provider's IAccountProvider. Live
// mailbox operations remain disabled until their own workflows can consume a scoped connection and handle refresh.
internal sealed class OAuthEmailProvider(TimeProvider time) : IEmailProvider
{
    public Task<IReadOnlyList<EmailMessage>> ListMessagesAsync(EmailMailbox mailbox, CancellationToken ct) =>
        throw new NotSupportedException("Live mailbox reads are not enabled.");

    public Task<InboxChanges> ReadInboxChangesAsync(HttpClient client, InboxReadRequest request, CancellationToken ct) =>
        request.Provider switch
        {
            ConnectedAccountSettings.Graph => GraphInboxReader.ReadAsync(client, request, time, ct),
            ConnectedAccountSettings.Google => GmailInboxReader.ReadAsync(client, request, ct),
            _ => throw new NotSupportedException("Inbox sync is not available for this provider.")
        };

    public Task MoveMessageAsync(EmailMailbox mailbox, string messageId, string destinationFolder, CancellationToken ct) =>
        throw new NotSupportedException("Live mailbox writes are not enabled.");

    internal static void ThrowIfUnavailable(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new EmailProviderException(EmailProviderFailure.Throttled);
        }
        if ((int)response.StatusCode >= 500)
        {
            throw new EmailProviderException(EmailProviderFailure.Transient);
        }
    }

    internal static string? ReadString(JsonElement json, string key) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
