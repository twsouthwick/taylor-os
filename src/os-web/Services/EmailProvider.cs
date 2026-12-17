using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OAuth;

namespace TayOs.Services;

internal sealed record EmailMailbox(Guid OwnerId, string ProviderAccountId);
// From and Body are untrusted provider text, read only by owner-scoped jobs such as Copilot mail work (#79).
internal sealed record EmailMessage(string Id, string Subject, string Folder, string From = "", string Body = "");

/// <summary>One Inbox message as read from a provider. All text is untrusted provider data.</summary>
internal sealed record InboxMessage(string Id, string Sender, string Subject, DateTimeOffset ReceivedAt, bool IsRead, string? Preview);

/// <summary>A read-only Inbox read. Pass <see cref="Cursor"/> null to start a full snapshot.</summary>
internal sealed record InboxReadRequest(EmailMailbox Mailbox, string Provider, string AccessToken, string? Cursor);

/// <summary>
/// One page of Inbox changes. <see cref="IsFullSnapshot"/> pages list every current message, so
/// messages missing from the whole snapshot were removed. Continue with <see cref="NextCursor"/>
/// while <see cref="HasMore"/> is true; only the cursor of the final page is a resumable cursor.
/// </summary>
internal sealed record InboxChanges(
    IReadOnlyList<InboxMessage> Upserts, IReadOnlyList<string> Removed, string NextCursor, bool HasMore, bool IsFullSnapshot);

internal enum EmailProviderFailure { ReconnectRequired, Throttled, Transient, CursorExpired }

internal sealed class EmailProviderException(EmailProviderFailure failure) : Exception(failure.ToString())
{
    public EmailProviderFailure Failure { get; } = failure;
}

internal interface IEmailProvider
{
    Task<OAuthTokenResponse> ExchangeAsync(Guid ownerId, HttpClient client, OAuthOptions options, OAuthCodeExchangeContext exchange, CancellationToken ct);
    Task<ProviderAccount?> GetAccountAsync(Guid ownerId, HttpClient client, string endpoint, string accessToken, CancellationToken ct);
    Task<IReadOnlyList<EmailMessage>> ListMessagesAsync(EmailMailbox mailbox, CancellationToken ct);

    /// <summary>Reads Inbox changes. Implementations must only issue provider reads.</summary>
    Task<InboxChanges> ReadInboxChangesAsync(HttpClient client, InboxReadRequest request, CancellationToken ct);

    Task MoveMessageAsync(EmailMailbox mailbox, string messageId, string destinationFolder, CancellationToken ct);
}

// Both registrations use the providers' standard OAuth and UserInfo APIs. Live mailbox operations
// remain disabled until their own workflows can consume a scoped connection and handle refresh.
internal sealed class OAuthEmailProvider(TimeProvider time) : IEmailProvider
{
    public async Task<OAuthTokenResponse> ExchangeAsync(
        Guid ownerId, HttpClient client, OAuthOptions options, OAuthCodeExchangeContext exchange, CancellationToken ct)
    {
        if (!exchange.Properties.Items.Remove(OAuthConstants.CodeVerifierKey, out var verifier) || string.IsNullOrEmpty(verifier))
        {
            return Rejected();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, options.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = options.ClientId,
                ["client_secret"] = options.ClientSecret,
                ["redirect_uri"] = exchange.RedirectUri,
                ["code"] = exchange.Code,
                [OAuthConstants.CodeVerifierKey] = verifier
            })
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, ct);
        ThrowIfUnavailable(response);
        if (!response.IsSuccessStatusCode)
        {
            return Rejected();
        }

        using var body = await response.Content.ReadAsStreamAsync(ct);
        var json = await JsonDocument.ParseAsync(body, cancellationToken: ct);
        if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.TryGetProperty("error", out _))
        {
            json.Dispose();
            return Rejected();
        }
        return OAuthTokenResponse.Success(json);
    }

    public async Task<ProviderAccount?> GetAccountAsync(Guid ownerId, HttpClient client, string endpoint, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, ct);
        ThrowIfUnavailable(response);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        using var body = await response.Content.ReadAsStreamAsync(ct);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct);
        var subject = ReadString(json.RootElement, "sub");
        if (subject is not { Length: > 0 and <= 255 } || subject.Any(c => c is <= ' ' or > '~'))
        {
            return null;
        }

        var email = DisplayText(ReadString(json.RootElement, "email"));
        var name = DisplayText(ReadString(json.RootElement, "name"));
        return new ProviderAccount(subject, email ?? name ?? "Connected account");
    }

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

    private static string? DisplayText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl) ? value.Trim() : null;

    private static OAuthTokenResponse Rejected() =>
        OAuthTokenResponse.Failed(new InvalidOperationException("The provider rejected the code exchange."));
}
