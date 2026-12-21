using System.Buffers.Text;
using System.Net;
using System.Text.Json;
using Google.Apis.Gmail.v1;

namespace TayOs.Google;

/// <summary>
/// Reads a message's MIME content with <c>messages.get?format=raw</c>. The response is capped before it is buffered, and the
/// encoded message is checked against the byte cap before it is decoded.
/// </summary>
internal sealed class GmailRawMessageFeature(AccountBinding binding) : IRawMessageFeature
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
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired && binding.Tokens.CanRetryRejected)
        {
            await authorize(ct);
            await binding.Tokens.RefreshAsync(ct);
            return await ReadOnceAsync();
        }

        async Task<RawMessage> ReadOnceAsync()
        {
            await authorize(ct);
            var access = await binding.Tokens.GetAsync(ct);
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
            using var response = await GoogleSdkSession.SendRawAsync(binding.Http, request, access, ct,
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
            string? raw;
            try
            {
                using var json = JsonDocument.Parse(body);
                if (json.RootElement.ValueKind != JsonValueKind.Object || ProviderResponses.ReadString(json.RootElement, "id") != messageId)
                {
                    throw new AccountProviderException(AccountProviderFailure.Transient);
                }
                raw = ProviderResponses.ReadString(json.RootElement, "raw");
            }
            catch (JsonException)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
            if (raw is null)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
            if (Base64Url.GetMaxDecodedLength(raw.Length) > maxBytes + 2)
            {
                return RawMessage.TooLarge;
            }
            try
            {
                // Gmail uses base64url; accept standard Base64 as the conversation reader does.
                var bytes = raw.AsSpan().IndexOfAny("+/") >= 0 ? Convert.FromBase64String(raw) : Base64Url.DecodeFromChars(raw);
                return bytes.Length > maxBytes ? RawMessage.TooLarge : RawMessage.Read(bytes);
            }
            catch (FormatException)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
        }
    }
}
