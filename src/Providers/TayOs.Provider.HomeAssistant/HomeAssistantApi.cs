using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TayOs.Accounts;

namespace TayOs.Provider.HomeAssistant;

/// <summary>
/// Bounded, read-only REST requests to a Home Assistant server. Responses are untrusted: each one is size-limited, parsed
/// without keeping provider text in exceptions, and any malformed or oversized response fails the whole read.
/// </summary>
internal static partial class HomeAssistantApi
{
    internal const int MaxResponseBytes = 4 * 1024 * 1024;
    private const int MaxEntityIdLength = 255;

    /// <summary>Reads the integrations the server has loaded, so a read can tell "none set up" from a failure.</summary>
    internal static async Task<IReadOnlySet<string>> ReadComponentsAsync(HttpClient client, CancellationToken ct)
    {
        using var config = await GetJsonAsync(client, "api/config", ct);
        if (config.RootElement.ValueKind != JsonValueKind.Object
            || !config.RootElement.TryGetProperty("components", out var components) || components.ValueKind != JsonValueKind.Array)
            throw Incomplete();
        var loaded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in components.EnumerateArray())
        {
            if (component.ValueKind == JsonValueKind.String && component.GetString() is { } name)
                loaded.Add(name);
        }
        return loaded;
    }

    internal static Task<JsonDocument> GetJsonAsync(HttpClient client, string path, CancellationToken ct) =>
        SendJsonAsync(client, new HttpRequestMessage(HttpMethod.Get, path), ct);

    /// <summary>Like <see cref="GetJsonAsync"/>, but returns null when the server answers 404.</summary>
    internal static Task<JsonDocument?> GetJsonOrMissingAsync(HttpClient client, string path, CancellationToken ct) =>
        SendJsonAsync(client, new HttpRequestMessage(HttpMethod.Get, path), missingIsNull: true, ct);

    internal static async Task<JsonDocument> SendJsonAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct) =>
        (await SendJsonAsync(client, request, missingIsNull: false, ct))!;

    private static async Task<JsonDocument?> SendJsonAsync(HttpClient client, HttpRequestMessage request, bool missingIsNull,
        CancellationToken ct)
    {
        using (request)
        {
            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new AccountProviderException(AccountProviderFailure.Throttled);
                if ((int)response.StatusCode >= 500)
                    throw new AccountProviderException(AccountProviderFailure.Transient);
                if (missingIsNull && response.StatusCode == HttpStatusCode.NotFound)
                    return null;
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxResponseBytes)
                    throw Incomplete();

                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                var body = await ReadBoundedAsync(stream, ct);
                try
                {
                    return JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
                }
                catch (JsonException)
                {
                    // Parser messages can quote the response; keep them out of the exception.
                    throw Incomplete();
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
                throw Incomplete();
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>Whether <paramref name="entityId"/> is a well-formed entity in <paramref name="domain"/>, safe to put in a path.</summary>
    internal static bool IsEntity(string? entityId, string domain) =>
        entityId is { Length: <= MaxEntityIdLength } id && id.StartsWith(domain + ".", StringComparison.Ordinal)
            && EntityPattern().IsMatch(id);

    /// <summary>Removes control characters (keeping line breaks when asked), trims, and shortens to <paramref name="maxLength"/>.</summary>
    internal static string? Text(JsonElement parent, string property, int maxLength, bool multiline = false)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(property, out var value)
            || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String)
            throw Incomplete();
        return Clean(value.GetString()!, maxLength, multiline);
    }

    internal static string? Clean(string text, int maxLength, bool multiline = false)
    {
        var builder = new StringBuilder(Math.Min(text.Length, maxLength));
        foreach (var c in text.ReplaceLineEndings("\n"))
        {
            // Stop before a pair that wouldn't fit, so shortening never leaves half a character.
            if (builder.Length >= maxLength || char.IsHighSurrogate(c) && builder.Length + 1 >= maxLength)
                break;
            if (c == '\n' && multiline)
                builder.Append(c);
            else if (c is '\n' or '\t')
                builder.Append(' ');
            else if (!char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)
                builder.Append(c);
        }
        var cleaned = builder.ToString().Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>The raw string value for identities and wire formats, or null when absent; any other kind is malformed.</summary>
    internal static string? Raw(JsonElement parent, string property)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(property, out var value)
            || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw Incomplete();
    }

    internal static DateOnly? ParseDate(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    /// <summary>Parses an ISO 8601 date and time that states its offset; a local time with no offset is ambiguous.</summary>
    internal static DateTimeOffset? ParseInstant(string text) =>
        text.Length is > 10 and <= 64 && text[10] == 'T' && OffsetPattern().IsMatch(text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant)
            ? instant : null;

    /// <summary>A readable fallback name from an entity's object ID, such as "shopping list" for todo.shopping_list.</summary>
    internal static string ObjectName(string entityId) => entityId[(entityId.IndexOf('.') + 1)..].Replace('_', ' ');

    internal static AccountProviderException Incomplete() => new(AccountProviderFailure.Incomplete);

    [GeneratedRegex("^[a-z0-9_]+\\.[a-z0-9_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex EntityPattern();

    [GeneratedRegex("(Z|[+-][0-9]{2}:[0-9]{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex OffsetPattern();
}
