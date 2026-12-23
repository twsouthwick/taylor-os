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
    private const int ChunkSize = 64 * 1024;

    /// <summary>
    /// Reads <paramref name="content"/> into a caller-owned array, or returns null as soon as it is known to exceed
    /// <paramref name="maxBytes"/>, from its declared length or while reading. Nothing past the limit is buffered.
    /// </summary>
    /// <exception cref="IOException">The body does not match its declared length or cannot fit in an array.</exception>
    public static async Task<byte[]?> ReadAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var declared = content.Headers.ContentLength;
        if (declared > maxBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(ct);
        if (declared is not { } length)
        {
            return await ReadUndeclaredAsync(stream, maxBytes, ct);
        }

        if (length > Array.MaxLength)
        {
            throw new IOException("The provider response is too large to fit in a byte array.");
        }

        var result = new byte[(int)length];
        await stream.ReadExactlyAsync(result, ct);
        if (!await ExceedsRemainingLimitAsync(stream, 0, ct))
        {
            return result;
        }

        // One extra byte was consumed. Discard only enough to distinguish a mismatch from overflow.
        if (length == maxBytes || await ExceedsRemainingLimitAsync(stream, maxBytes - length - 1, ct))
        {
            return null;
        }
        throw new IOException("The provider response exceeded its declared content length.");
    }

    private static async Task<byte[]?> ReadUndeclaredAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        var bufferLimit = (int)Math.Min(maxBytes, Array.MaxLength);
        List<byte[]>? chunks = null;
        byte[]? tail = null;
        var total = 0;
        var tailLength = 0;
        try
        {
            while (total < bufferLimit)
            {
                var length = Math.Min(ChunkSize, bufferLimit - total);
                tail = ArrayPool<byte>.Shared.Rent(length);
                tailLength = await stream.ReadAtLeastAsync(tail.AsMemory(0, length), length, throwOnEndOfStream: false, ct);
                total += tailLength;
                if (tailLength < ChunkSize)
                {
                    break;
                }

                (chunks ??= []).Add(tail);
                tail = null;
                tailLength = 0;
            }

            if (total == bufferLimit && await ExceedsRemainingLimitAsync(stream, 0, ct))
            {
                if (total == maxBytes)
                {
                    return null;
                }
                throw new IOException("The provider response is too large to fit in a byte array.");
            }
            if (total == 0)
            {
                return [];
            }

            var result = new byte[total];
            var offset = 0;
            if (chunks is not null)
            {
                foreach (var chunk in chunks)
                {
                    chunk.AsSpan(0, ChunkSize).CopyTo(result.AsSpan(offset));
                    offset += ChunkSize;
                }
            }
            tail.AsSpan(0, tailLength).CopyTo(result.AsSpan(offset));
            return result;
        }
        finally
        {
            if (tail is not null)
            {
                ArrayPool<byte>.Shared.Return(tail, clearArray: true);
            }
            if (chunks is not null)
            {
                foreach (var chunk in chunks)
                {
                    ArrayPool<byte>.Shared.Return(chunk, clearArray: true);
                }
            }
        }
    }

    private static async ValueTask<bool> ExceedsRemainingLimitAsync(Stream stream, long remaining, CancellationToken ct)
    {
        var probe = ArrayPool<byte>.Shared.Rent((int)Math.Min(ChunkSize - 1, remaining) + 1);
        try
        {
            while (true)
            {
                var length = (int)Math.Min(ChunkSize - 1, remaining) + 1;
                var read = await stream.ReadAsync(probe.AsMemory(0, length), ct);
                if (read == 0)
                {
                    return false;
                }
                if (read > remaining)
                {
                    return true;
                }
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(probe, clearArray: true);
        }
    }
}
