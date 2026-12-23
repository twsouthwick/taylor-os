using System.Buffers;
using System.Net;
using System.Text.Json;
using TayOs.Accounts;

namespace TayOs.Services;

/// <summary>One Inbox read from a cursor, with the account's current access token.</summary>
public sealed record InboxReadRequest(string AccessToken, string? Cursor, bool EntireInbox = false)
{
    public override string ToString() => nameof(InboxReadRequest);
}

/// <summary>Response checks shared by the account providers' OAuth, token and mail requests.</summary>
public static class ProviderResponses
{
    public static void ThrowIfUnavailable(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new AccountProviderException(AccountProviderFailure.Throttled);
        }
        if ((int)response.StatusCode >= 500)
        {
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }
    }

    public static string? ReadString(JsonElement json, string key) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}

public static class InboxReaderHttp
{
    /// <summary>Maps a buffered provider response to its status and JSON body, shared by every Inbox reader.</summary>
    public static async Task<(HttpStatusCode Status, JsonDocument? Body)> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        ProviderResponses.ThrowIfUnavailable(response);
        if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently or HttpStatusCode.TemporaryRedirect)
        {
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }

        await using var body = await response.Content.ReadAsStreamAsync(ct);
        JsonDocument? json = null;
        try
        {
            json = await JsonDocument.ParseAsync(body, cancellationToken: ct);
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
        }
        if (response.IsSuccessStatusCode && json?.RootElement.ValueKind != JsonValueKind.Object)
        {
            json?.Dispose();
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }
        return (response.StatusCode, json);
    }

    public static string ErrorText(JsonDocument? body) => body?.RootElement.ValueKind == JsonValueKind.Object
        && body.RootElement.TryGetProperty("error", out var error) ? error.ToString() : string.Empty;
}

public static class BoundedContent
{
    /// <summary>
    /// Reads <paramref name="content"/> into memory, or returns null as soon as it is known to exceed
    /// <paramref name="maxBytes"/>, from its declared length or while reading. Nothing past the limit is buffered.
    /// </summary>
    public static async Task<byte[]?> ReadAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (content.Headers.ContentLength is { } declared && declared > maxBytes)
        {
            return null;
        }
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        const int chunkSize = 64 * 1024;
        var chunk = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(chunk.AsMemory(0, chunkSize), ct)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                {
                    return null;
                }
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk, clearArray: true);
        }
    }
}
