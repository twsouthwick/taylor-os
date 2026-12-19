using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Kiota.Abstractions;

namespace TayOs.Services;

// Inbox readers only send GET requests to the provider's mail APIs. Taylor OS state such as
// "handled" never reaches the provider, and the readers have no code path that writes mail.
internal static class InboxReaderHttp
{
    public static async Task<(HttpStatusCode Status, JsonDocument? Body)> GetAsync(
        HttpClient client, string url, string accessToken, CancellationToken ct, params string[] prefer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        foreach (var value in prefer)
        {
            request.Headers.TryAddWithoutValidation("Prefer", value);
        }

        // Buffer the whole body inside SendAsync, so the client's timeout and buffer limit also bound a stalled or huge body.
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
        return await ReadAsync(response, ct);
    }

    /// <summary>Maps a buffered provider response to its status and JSON body, shared by every Inbox reader.</summary>
    public static async Task<(HttpStatusCode Status, JsonDocument? Body)> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        OAuthEmailProvider.ThrowIfUnavailable(response);
        if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently or HttpStatusCode.TemporaryRedirect)
        {
            throw new EmailProviderException(EmailProviderFailure.Transient);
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
            throw new EmailProviderException(EmailProviderFailure.Transient);
        }
        return (response.StatusCode, json);
    }

    public static string ErrorText(JsonDocument? body) => body?.RootElement.ValueKind == JsonValueKind.Object
        && body.RootElement.TryGetProperty("error", out var error) ? error.ToString() : string.Empty;
}

/// <summary>
/// Reads the Outlook Inbox with Microsoft Graph delta queries through the Graph SDK. Cursors are the provider's own
/// next and delta links, so cursors stored before the SDK keep working.
/// </summary>
internal static class GraphInboxReader
{
    internal static readonly string[] Fields = ["subject", "from", "receivedDateTime", "isRead", "bodyPreview", "conversationId"];

    /// <summary>A snapshot covers this window so a large Inbox still finishes; the delta link then tracks later changes.</summary>
    internal static readonly TimeSpan SnapshotWindow = TimeSpan.FromDays(30);

    internal static RequestInformation InitialRequest(GraphSdkSession graph, DateTimeOffset now) =>
        graph.Client.Me.MailFolders["inbox"].Messages.Delta.ToGetRequestInformation(config =>
        {
            config.QueryParameters.Select = Fields;
            config.QueryParameters.Filter = "receivedDateTime ge "
                + (now - SnapshotWindow).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        });
    private const string FullPrefix = "full:";
    private const string DeltaPrefix = "delta:";

    public static async Task<InboxChanges> ReadAsync(HttpClient client, InboxReadRequest request, TimeProvider time, CancellationToken ct)
    {
        var graph = new GraphSdkSession(client, request.AccessToken);
        var (url, full) = request.Cursor switch
        {
            null => (null, true),
            { } c when c.StartsWith(FullPrefix, StringComparison.Ordinal) => (c[FullPrefix.Length..], true),
            { } c when c.StartsWith(DeltaPrefix, StringComparison.Ordinal) => (c[DeltaPrefix.Length..], false),
            _ => throw new EmailProviderException(EmailProviderFailure.CursorExpired)
        };
        RequestInformation page;
        if (url is null)
        {
            page = InitialRequest(graph, time.GetUtcNow());
        }
        // Cursors are provider links. Never send the delegated token anywhere except Graph.
        else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && GraphSdkSession.IsGraphEndpoint(uri))
        {
            page = GraphSdkSession.Get(uri);
        }
        else
        {
            throw new EmailProviderException(EmailProviderFailure.CursorExpired);
        }
        page.Headers.Add("Prefer", "odata.maxpagesize=50");
        page.Headers.Add("Prefer", "IdType=\"ImmutableId\"");

        HttpStatusCode status;
        JsonDocument? body;
        using (var response = await graph.SendRawAsync(page, ct))
        {
            (status, body) = await InboxReaderHttp.ReadAsync(response, ct);
        }
        using (body)
        {
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
            }
            if (status is HttpStatusCode.Gone || (status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
                && InboxReaderHttp.ErrorText(body).Contains("sync", StringComparison.OrdinalIgnoreCase)))
            {
                throw new EmailProviderException(EmailProviderFailure.CursorExpired);
            }
            if ((int)status is < 200 or > 299 || body is null)
            {
                throw new EmailProviderException(EmailProviderFailure.Transient);
            }

            var root = body.RootElement;
            List<InboxMessage> upserts = [];
            List<string> removed = [];
            if (root.TryGetProperty("value", out var values) && values.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in values.EnumerateArray())
                {
                    if (OAuthEmailProvider.ReadString(item, "id") is not { Length: > 0 and <= 512 } id)
                    {
                        continue;
                    }
                    if (item.TryGetProperty("@removed", out _))
                    {
                        removed.Add(id);
                        continue;
                    }
                    upserts.Add(new InboxMessage(id, Sender(item),
                        InboxText.Clean(OAuthEmailProvider.ReadString(item, "subject"), 512),
                        DateTimeOffset.TryParse(OAuthEmailProvider.ReadString(item, "receivedDateTime"), CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal, out var received) ? received : DateTimeOffset.UnixEpoch,
                        item.TryGetProperty("isRead", out var read) && read.ValueKind == JsonValueKind.True,
                        InboxText.Clean(OAuthEmailProvider.ReadString(item, "bodyPreview"), 1024),
                        ThreadId(OAuthEmailProvider.ReadString(item, "conversationId"))));
                }
            }

            if (OAuthEmailProvider.ReadString(root, "@odata.nextLink") is { } next)
            {
                return new InboxChanges(upserts, removed, (full ? FullPrefix : DeltaPrefix) + next, true, full);
            }
            if (OAuthEmailProvider.ReadString(root, "@odata.deltaLink") is { } delta)
            {
                return new InboxChanges(upserts, removed, DeltaPrefix + delta, false, full);
            }
            throw new EmailProviderException(EmailProviderFailure.Transient);
        }
    }

    /// <summary>Keeps a provider thread id only when it fits the stored column; anything else means no thread.</summary>
    private static string? ThreadId(string? value) => value is { Length: > 0 and <= 512 } ? value : null;

    private static string Sender(JsonElement item)
    {
        if (!item.TryGetProperty("from", out var from) || from.ValueKind != JsonValueKind.Object
            || !from.TryGetProperty("emailAddress", out var address))
        {
            return string.Empty;
        }
        var email = InboxText.Clean(OAuthEmailProvider.ReadString(address, "address"), 254);
        // The stored sender is at most 256 characters, so the name gets whatever "name <email>" leaves.
        var name = InboxText.Clean(OAuthEmailProvider.ReadString(address, "name"), Math.Max(0, 256 - email.Length - 3));
        return name.Length == 0 || name == email ? email : email.Length == 0
            ? InboxText.Clean(OAuthEmailProvider.ReadString(address, "name"), 256) : $"{name} <{email}>";
    }
}

internal static class GmailInboxReader
{
    internal const string Api = "https://gmail.googleapis.com/gmail/v1/users/me/";
    internal const int SnapshotLimit = 500;
    private const string FullPrefix = "full:";
    private const string HistoryPrefix = "history:";

    public static async Task<InboxChanges> ReadAsync(HttpClient client, InboxReadRequest request, CancellationToken ct)
    {
        var cursor = request.Cursor;
        if (cursor is null)
        {
            using var profile = await GetAsync(client, request, "profile", ct) ?? throw new EmailProviderException(EmailProviderFailure.Transient);
            return await ReadSnapshotAsync(client, request, HistoryId(profile.RootElement), 0, null, ct);
        }

        var parts = cursor.Split(':');
        if (cursor.StartsWith(FullPrefix, StringComparison.Ordinal) && parts.Length == 4 && IsHistoryId(parts[1])
            && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count) && IsToken(parts[3]))
        {
            return await ReadSnapshotAsync(client, request, parts[1], count, parts[3], ct);
        }
        if (cursor.StartsWith(HistoryPrefix, StringComparison.Ordinal) && parts.Length == 3 && IsHistoryId(parts[1]) && IsToken(parts[2]))
        {
            return await ReadHistoryAsync(client, request, parts[1], parts[2], ct);
        }
        if (IsHistoryId(cursor))
        {
            return await ReadHistoryAsync(client, request, cursor, null, ct);
        }
        throw new EmailProviderException(EmailProviderFailure.CursorExpired);
    }

    private static async Task<InboxChanges> ReadSnapshotAsync(HttpClient client, InboxReadRequest request,
        string historyId, int count, string? pageToken, CancellationToken ct)
    {
        var pageSize = Math.Min(100, SnapshotLimit - count);
        var path = $"messages?labelIds=INBOX&maxResults={pageSize}" + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}");
        using var page = await GetAsync(client, request, path, ct) ?? throw new EmailProviderException(EmailProviderFailure.Transient);
        List<InboxMessage> upserts = [];
        foreach (var id in Ids(page.RootElement, "messages"))
        {
            if (await GetMessageAsync(client, request, id, ct) is { } message)
            {
                upserts.Add(message);
            }
        }

        count += upserts.Count;
        if (OAuthEmailProvider.ReadString(page.RootElement, "nextPageToken") is { } next && IsToken(next) && count < SnapshotLimit)
        {
            return new InboxChanges(upserts, [], $"{FullPrefix}{historyId}:{count}:{next}", true, true);
        }
        return new InboxChanges(upserts, [], historyId, false, true);
    }

    private static async Task<InboxChanges> ReadHistoryAsync(HttpClient client, InboxReadRequest request,
        string startHistoryId, string? pageToken, CancellationToken ct)
    {
        var path = $"history?startHistoryId={startHistoryId}&maxResults=100" + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}");
        using var page = await GetAsync(client, request, path, ct, notFound: EmailProviderFailure.CursorExpired)
            ?? throw new EmailProviderException(EmailProviderFailure.CursorExpired);
        var root = page.RootElement;
        HashSet<string> deleted = new(StringComparer.Ordinal);
        HashSet<string> changed = new(StringComparer.Ordinal);
        if (root.TryGetProperty("history", out var history) && history.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in history.EnumerateArray())
            {
                foreach (var id in Ids(entry, "messagesDeleted", nested: true))
                {
                    deleted.Add(id);
                }
                foreach (var key in new[] { "messagesAdded", "labelsAdded", "labelsRemoved" })
                {
                    foreach (var id in Ids(entry, key, nested: true))
                    {
                        changed.Add(id);
                    }
                }
            }
        }

        List<InboxMessage> upserts = [];
        List<string> removed = [.. deleted];
        foreach (var id in changed.Where(id => !deleted.Contains(id)))
        {
            if (await GetMessageAsync(client, request, id, ct) is { } message)
            {
                upserts.Add(message);
            }
            else
            {
                removed.Add(id);
            }
        }

        if (OAuthEmailProvider.ReadString(root, "nextPageToken") is { } next && IsToken(next))
        {
            return new InboxChanges(upserts, removed, $"{HistoryPrefix}{startHistoryId}:{next}", true, false);
        }
        return new InboxChanges(upserts, removed, HistoryId(root), false, false);
    }

    // Returns null when the message no longer exists or has left the Inbox.
    private static async Task<InboxMessage?> GetMessageAsync(HttpClient client, InboxReadRequest request, string id, CancellationToken ct)
    {
        using var json = await GetAsync(client, request,
            $"messages/{Uri.EscapeDataString(id)}?format=metadata&metadataHeaders=From&metadataHeaders=Subject", ct);
        if (json is null)
        {
            return null;
        }

        var root = json.RootElement;
        var labels = root.TryGetProperty("labelIds", out var labelIds) && labelIds.ValueKind == JsonValueKind.Array
            ? labelIds.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.String).Select(l => l.GetString()).ToHashSet()
            : [];
        if (!labels.Contains("INBOX"))
        {
            return null;
        }

        string? from = null, subject = null;
        if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Array)
        {
            foreach (var header in headers.EnumerateArray())
            {
                var name = OAuthEmailProvider.ReadString(header, "name");
                if (string.Equals(name, "From", StringComparison.OrdinalIgnoreCase))
                {
                    from ??= OAuthEmailProvider.ReadString(header, "value");
                }
                else if (string.Equals(name, "Subject", StringComparison.OrdinalIgnoreCase))
                {
                    subject ??= OAuthEmailProvider.ReadString(header, "value");
                }
            }
        }

        var received = long.TryParse(OAuthEmailProvider.ReadString(root, "internalDate"), NumberStyles.None,
            CultureInfo.InvariantCulture, out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : DateTimeOffset.UnixEpoch;
        return new InboxMessage(id, InboxText.Clean(from, 256), InboxText.Clean(subject, 512), received,
            !labels.Contains("UNREAD"),
            InboxText.Clean(WebUtility.HtmlDecode(OAuthEmailProvider.ReadString(root, "snippet")), 1024),
            OAuthEmailProvider.ReadString(root, "threadId") is { } threadId && IsToken(threadId) ? threadId : null);
    }

    private static async Task<JsonDocument?> GetAsync(HttpClient client, InboxReadRequest request, string path, CancellationToken ct,
        EmailProviderFailure? notFound = null)
    {
        var (status, body) = await InboxReaderHttp.GetAsync(client, Api + path, request.AccessToken, ct);
        if (status is >= HttpStatusCode.OK and <= (HttpStatusCode)299)
        {
            return body;
        }

        var error = InboxReaderHttp.ErrorText(body);
        body?.Dispose();
        if (status == HttpStatusCode.NotFound)
        {
            return notFound is { } failure ? throw new EmailProviderException(failure) : null;
        }
        if (status == HttpStatusCode.Forbidden && error.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase))
        {
            throw new EmailProviderException(EmailProviderFailure.Throttled);
        }
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }
        throw new EmailProviderException(EmailProviderFailure.Transient);
    }

    private static IEnumerable<string> Ids(JsonElement element, string key, bool nested = false)
    {
        if (!element.TryGetProperty(key, out var items) || items.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }
        foreach (var item in items.EnumerateArray())
        {
            var message = nested && item.ValueKind == JsonValueKind.Object && item.TryGetProperty("message", out var m) ? m : item;
            if (OAuthEmailProvider.ReadString(message, "id") is { } id && IsToken(id))
            {
                yield return id;
            }
        }
    }

    private static string HistoryId(JsonElement root) =>
        OAuthEmailProvider.ReadString(root, "historyId") is { } id && IsHistoryId(id)
            ? id : throw new EmailProviderException(EmailProviderFailure.Transient);

    private static bool IsHistoryId(string value) =>
        value.Length is > 0 and <= 20 && value.All(char.IsAsciiDigit);

    private static bool IsToken(string value) =>
        value.Length is > 0 and <= 512 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
