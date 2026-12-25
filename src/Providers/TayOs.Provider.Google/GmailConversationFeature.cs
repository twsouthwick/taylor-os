using System.Buffers;
using System.Buffers.Text;
using System.Net;
using System.Text;
using Google.Apis.Gmail.v1;
using Google.Apis.Gmail.v1.Data;
using Google.Apis.Requests;
using Microsoft.Extensions.DependencyInjection;
using static TayOs.Mail.ConversationContent;

namespace TayOs.Provider.Google;

internal sealed class GmailConversationFeature(IAccountFeatureContext context) : IConversationFeature, IMessageBodyFeature
{
    public async Task<IReadOnlyList<ConversationMessage>> ReadAsync(TriageThread thread, ProviderRequestCheck authorize, CancellationToken ct)
    {
        try
        {
            return await ReadThreadAsync();
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired && context.Tokens.CanRetryRejected)
        {
            await authorize(ct);
            await context.Tokens.RefreshAsync(ct);
            return await ReadThreadAsync();
        }

        async Task<IReadOnlyList<ConversationMessage>> ReadThreadAsync() =>
            Complete(thread, await ReadMessagesAsync(context.Http, thread.ConversationId, thread.Targets.First().Id, TokenAsync, ct));

        async Task<string> TokenAsync(CancellationToken token)
        {
            await authorize(token);
            var access = await context.Tokens.GetAsync(token);
            await authorize(token);
            return access;
        }
    }

    public async Task<ConversationMessage> ReadBodyAsync(string messageId, ProviderRequestCheck authorize, CancellationToken ct)
    {
        try
        {
            return await ReadAsync();
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired && context.Tokens.CanRetryRejected)
        {
            await authorize(ct);
            await context.Tokens.RefreshAsync(ct);
            return await ReadAsync();
        }

        async Task<ConversationMessage> ReadAsync()
        {
            var get = GoogleSdkSession.Gmail.Users.Messages.Get("me", messageId);
            get.Format = UsersResource.MessagesResource.GetRequest.FormatEnum.Full;
            var message = await GmailGetAsync(context.Http, get, TokenAsync, ct);
            if (message.Id != messageId) throw Incomplete();
            var body = await FromGmailAsync(message, context.Http, TokenAsync, ct);
            return body with { Body = CheckedText(body.Body) };
        }

        async Task<string> TokenAsync(CancellationToken token)
        {
            await authorize(token);
            var access = await context.Tokens.GetAsync(token);
            await authorize(token);
            return access;
        }
    }

    private async Task<List<ConversationMessage>> ReadMessagesAsync(HttpClient client, string? conversationId, string anchor,
        Func<CancellationToken, Task<string>> authorize, CancellationToken ct)
    {
        if (conversationId is null)
        {
            var get = GoogleSdkSession.Gmail.Users.Messages.Get("me", anchor);
            get.Format = UsersResource.MessagesResource.GetRequest.FormatEnum.Full;
            var message = await GmailGetAsync(client, get, authorize, ct);
            if (message.Id != anchor) throw Incomplete();
            if (string.IsNullOrEmpty(message.ThreadId)) return [await FromGmailAsync(message, client, authorize, ct)];
            conversationId = message.ThreadId;
        }

        // Unlike Graph, Gmail's Threads.get returns the complete thread in one response; no folder/label filter or page token.
        var threadRequest = GoogleSdkSession.Gmail.Users.Threads.Get("me", conversationId);
        threadRequest.Format = UsersResource.ThreadsResource.GetRequest.FormatEnum.Full;
        var thread = await GmailGetAsync(client, threadRequest, authorize, ct);
        if (thread.Id != conversationId || thread.Messages is not { Count: > 0 } parts) throw Incomplete();
        var messages = new List<ConversationMessage>();
        var budget = 0;
        foreach (var message in parts)
        {
            if (message is null || message.ThreadId != conversationId) throw Incomplete();
            Add(messages, await FromGmailAsync(message, client, authorize, ct), ref budget);
        }
        return messages;
    }

    private static async Task<T> GmailGetAsync<T>(HttpClient client, IClientServiceRequest<T> request,
        Func<CancellationToken, Task<string>> authorize, CancellationToken ct) where T : class
    {
        var (status, result, error) = await GoogleSdkSession.GetAsync(client, request, await authorize(ct), ct);
        if (result is not null) return result;
        throw status switch
        {
            HttpStatusCode.Forbidden when error.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase)
                => new AccountProviderException(AccountProviderFailure.Throttled),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new AccountProviderException(AccountProviderFailure.ReconnectRequired),
            HttpStatusCode.NotFound => Incomplete(),
            _ => new AccountProviderException(AccountProviderFailure.Transient)
        };
    }

    private async Task<ConversationMessage> FromGmailAsync(Message message, HttpClient client,
        Func<CancellationToken, Task<string>> authorize, CancellationToken ct)
    {
        if (message.Id is not { Length: > 0 } id || message.Payload is not { } payload
            || message.InternalDate is not long ms || ms < 0 || ms > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            throw Incomplete();
        var text = await MimeTextAsync(payload, 0, id, client, authorize, ct);
        return new(id, DateTimeOffset.FromUnixTimeMilliseconds(ms), Header(payload, "From") ?? "", Header(payload, "Subject") ?? "", text ?? "");
    }

    private async Task<string?> MimeTextAsync(MessagePart part, int depth, string messageId, HttpClient client,
        Func<CancellationToken, Task<string>> authorize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth >= 32 || part.MimeType is not { Length: > 0 } mediaType) throw Incomplete();
        if (!string.IsNullOrEmpty(part.Filename)
            || Header(part, "Content-Disposition")?.Split(';', 2)[0].Trim().Equals("attachment", StringComparison.OrdinalIgnoreCase) == true)
            return null;
        mediaType = mediaType.ToLowerInvariant();
        if (mediaType.StartsWith("multipart/", StringComparison.Ordinal))
        {
            if (part.Parts is not { Count: > 0 } parts) throw Incomplete();
            if (mediaType == "multipart/alternative")
            {
                // Prefer plain text over the HTML representation of the same content.
                foreach (var child in parts.OrderBy(p => p?.MimeType == "text/plain" ? 0 : 1))
                    if (await MimeTextAsync(child ?? throw Incomplete(), depth + 1, messageId, client, authorize, ct)
                        is { Length: > 0 } alternative) return alternative;
                return null;
            }
            var text = new StringBuilder();
            foreach (var child in parts)
            {
                if (await MimeTextAsync(child ?? throw Incomplete(), depth + 1, messageId, client, authorize, ct)
                    is { Length: > 0 } value)
                {
                    if (text.Length + value.Length + 1 > MaxConversationChars) throw Incomplete();
                    text.AppendLine(value);
                }
            }
            return text.ToString();
        }
        if (mediaType is not ("text/html" or "text/plain")) return null;
        if (part.Body is not { } body || body.Size > MaxConversationChars * 4) throw Incomplete();
        if (body is { Data: null, AttachmentId: { Length: > 0 } bodyId })
        {
            // Gmail may put an ordinary text body behind this endpoint. Named files and MIME attachments were excluded above.
            var request = GoogleSdkSession.Gmail.Users.Messages.Attachments.Get("me", messageId, bodyId);
            body = await GmailGetAsync(client, request, authorize, ct);
            if (body.Size != part.Body.Size) throw Incomplete();
        }
        if (body.Data is not { } data) return body.Size == 0 ? "" : throw Incomplete();
        if (data.Length > MaxConversationChars * 6) throw Incomplete();
        try
        {
            var contentType = Header(part, "Content-Type");
            var charset = System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var type)
                ? type.CharSet?.Trim('"') : null;
            var encoding = charset is null ? new UTF8Encoding(false, true)
                : Encoding.GetEncoding(charset, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            var buffer = ArrayPool<byte>.Shared.Rent(Base64Url.GetMaxDecodedLength(data.Length));
            string text;
            try
            {
                // Gmail normally uses base64url; keep accepting standard Base64 as the previous decoder did.
                var alphabet = data.AsSpan().IndexOfAny("-_+/");
                int written;
                var decoded = alphabet >= 0 && data[alphabet] is '+' or '/'
                    ? Convert.TryFromBase64Chars(data, buffer, out written)
                    : Base64Url.DecodeFromChars(data, buffer, out _, out written) == OperationStatus.Done;
                if (!decoded || (body.Size is > 0 && written != body.Size)) throw Incomplete();
                text = encoding.GetString(buffer.AsSpan(0, written));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
            return mediaType == "text/html" ? context.Services.GetRequiredService<IHtmlToText>().Convert(text) : CheckedText(text);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException)
        {
            throw Incomplete();
        }
    }

    private static string? Header(MessagePart part, string name) =>
        part.Headers?.FirstOrDefault(h => string.Equals(h?.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;

}
