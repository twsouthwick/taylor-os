using System.Buffers.Text;
using System.Net;
using System.Text;
using System.Text.Json;
using Google.Apis.Gmail.v1;

namespace TayOs.Provider.Google;

/// <summary>
/// Reads a message's MIME content with <c>messages.get?format=raw</c>. The response is capped before it is buffered, and the
/// encoded message is checked against the byte cap before it is decoded.
/// </summary>
internal sealed class GmailRawMessageFeature(IAccountFeatureContext context) : IRawMessageFeature
{
    // Room for the JSON envelope around the encoded message: IDs, labels, snippet and history fields.
    private const int EnvelopeBytes = 64 * 1024;

    public async Task<RawMessage> ReadAsync(string messageId, int maxBytes, ProviderRequestCheck authorize, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        try
        {
            return await ReadOnceAsync();
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired && context.Tokens.CanRetryRejected)
        {
            await authorize(ct);
            await context.Tokens.RefreshAsync(ct);
            return await ReadOnceAsync();
        }

        async Task<RawMessage> ReadOnceAsync()
        {
            await authorize(ct);
            var access = await context.Tokens.GetAsync(ct);
            await authorize(ct);
            var request = GoogleSdkSession.Gmail.Users.Messages.Get("me", messageId);
            request.Format = UsersResource.MessagesResource.GetRequest.FormatEnum.Raw;
            try
            {
                return await SendAsync(request, access);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                // Connection failures, broken body streams and HttpClient timeouts are transient; caller cancellation is not.
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
        }

        async Task<RawMessage> SendAsync(UsersResource.MessagesResource.GetRequest request, string access)
        {
            using var response = await GoogleSdkSession.SendRawAsync(context.Http, request, access, ct,
                HttpCompletionOption.ResponseHeadersRead);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    break;
                case HttpStatusCode.NotFound:
                    return RawMessage.NotFound;
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    // Gmail reports rate limits as 403 with a reason; the error body is small and needed to tell them apart.
                    var (_, error) = await InboxReaderHttp.ReadAsync(response, ct);
                    using (error)
                    {
                        throw InboxReaderHttp.ErrorText(error).Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase)
                            ? new AccountProviderException(AccountProviderFailure.Throttled)
                            : new AccountProviderException(AccountProviderFailure.ReconnectRequired);
                    }
                default:
                    ProviderResponses.ThrowIfUnavailable(response);
                    throw new AccountProviderException(AccountProviderFailure.Transient);
            }

            var limit = Base64.GetMaxEncodedToUtf8Length(maxBytes) + EnvelopeBytes;
            if (await BoundedContent.ReadAsync(response.Content, limit, ct) is not { } body)
            {
                return RawMessage.TooLarge;
            }
            return DecodeBody(body, messageId, maxBytes);
        }
    }

    private static RawMessage DecodeBody(ReadOnlySpan<byte> body, string messageId, int maxBytes)
    {
        try
        {
            var reader = new Utf8JsonReader(body);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }

            var matchesId = false;
            Utf8JsonReader raw = default;
            // Validate the whole envelope and keep the last value of duplicate properties, as JsonDocument did.
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isId = reader.ValueTextEquals("id"u8);
                var isRaw = reader.ValueTextEquals("raw"u8);
                reader.Read();
                if (isId)
                {
                    matchesId = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(messageId);
                }
                else if (isRaw)
                {
                    raw = reader;
                }
                reader.Skip();
            }
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read() || !matchesId || raw.TokenType != JsonTokenType.String)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }

            var encoded = raw.ValueSpan;
            var escaped = raw.ValueIsEscaped ? raw.GetString() : null;
            // Non-ASCII input can cross the byte limit without crossing the original UTF-16 length limit.
            if (Base64Url.GetMaxDecodedLength(escaped?.Length ?? encoded.Length) > maxBytes + 2
                && (escaped is not null || Base64Url.GetMaxDecodedLength(Encoding.UTF8.GetCharCount(encoded)) > maxBytes + 2))
            {
                return RawMessage.TooLarge;
            }

            // Gmail uses base64url; accept standard Base64 as the conversation reader does.
            if (escaped is not null)
            {
                var bytes = escaped.AsSpan().IndexOfAny("+/") >= 0 ? Convert.FromBase64String(escaped) : Base64Url.DecodeFromChars(escaped);
                return bytes.Length > maxBytes ? RawMessage.TooLarge : RawMessage.Read(bytes);
            }

            // Spaces are the only Base64 whitespace that can appear unescaped in a JSON string.
            var decoded = new byte[Base64Url.GetMaxDecodedLength(encoded.Length - encoded.Count((byte)' '))];
            var length = encoded.IndexOfAny("+/"u8) >= 0
                ? Base64.DecodeFromUtf8(encoded, decoded)
                : Base64Url.DecodeFromUtf8(encoded, decoded);
            return length > maxBytes ? RawMessage.TooLarge : RawMessage.Read(decoded.AsMemory(0, length));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }
    }
}
