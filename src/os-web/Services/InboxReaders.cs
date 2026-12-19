using System.Globalization;
using System.Net;
using System.Text.Json;
using Google.Apis.Gmail.v1;
using Microsoft.Kiota.Abstractions;

namespace TayOs.Services;

// Inbox readers only send GET requests, built by the provider's SDK, to the provider's mail APIs. Taylor OS state such as
// "handled" never reaches the provider, and the readers have no code path that writes mail.
internal static class InboxReaderHttp
{
    /// <summary>Maps a buffered provider response to its status and JSON body, shared by every Inbox reader.</summary>
    public static async Task<(HttpStatusCode Status, JsonDocument? Body)> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        OAuthEmailProvider.ThrowIfUnavailable(response);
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

/// <summary>
/// Reads the Outlook Inbox with Microsoft Graph delta queries through the Graph SDK. Cursors are the provider's own
/// next and delta links, so cursors stored before the SDK keep working.
/// </summary>
internal static class GraphInboxReader
{
    internal static readonly string[] Fields = ["subject", "from", "receivedDateTime", "isRead", "bodyPreview", "conversationId"];

    /// <summary>A snapshot covers this window so a large Inbox still finishes; the delta link then tracks later changes.</summary>
    internal static readonly TimeSpan SnapshotWindow = TimeSpan.FromDays(30);

    internal static RequestInformation InitialRequest(GraphSdkSession graph, DateTimeOffset now, bool entireInbox = false) =>
        graph.Client.Me.MailFolders["inbox"].Messages.Delta.ToGetRequestInformation(config =>
        {
            config.QueryParameters.Select = Fields;
            if (!entireInbox)
            {
                config.QueryParameters.Filter = "receivedDateTime ge "
                    + (now - SnapshotWindow).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            }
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
            _ => throw new AccountProviderException(AccountProviderFailure.CursorExpired)
        };
        RequestInformation page;
        if (url is null)
        {
            page = InitialRequest(graph, time.GetUtcNow(), request.EntireInbox);
        }
        // Cursors are provider links. Never send the delegated token anywhere except Graph.
        else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && GraphSdkSession.IsGraphEndpoint(uri))
        {
            page = GraphSdkSession.Get(uri);
        }
        else
        {
            throw new AccountProviderException(AccountProviderFailure.CursorExpired);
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
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            }
            if (status is HttpStatusCode.Gone || (status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
                && InboxReaderHttp.ErrorText(body).Contains("sync", StringComparison.OrdinalIgnoreCase)))
            {
                throw new AccountProviderException(AccountProviderFailure.CursorExpired);
            }
            if ((int)status is < 200 or > 299 || body is null)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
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
                        if (request.EntireInbox) throw new AccountProviderException(AccountProviderFailure.Incomplete);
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
            else if (request.EntireInbox)
            {
                throw new AccountProviderException(AccountProviderFailure.Incomplete);
            }

            if (OAuthEmailProvider.ReadString(root, "@odata.nextLink") is { } next)
            {
                return new InboxChanges(upserts, removed, (full ? FullPrefix : DeltaPrefix) + next, true, full);
            }
            if (OAuthEmailProvider.ReadString(root, "@odata.deltaLink") is { } delta)
            {
                return new InboxChanges(upserts, removed, DeltaPrefix + delta, false, full);
            }
            throw new AccountProviderException(AccountProviderFailure.Transient);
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

/// <summary>
/// Reads the Gmail Inbox with the official Gmail v1 client: a bounded snapshot, then history deltas. Cursors are Taylor
/// OS strings holding Gmail history IDs and page tokens, so cursors stored before the SDK keep working.
/// </summary>
internal static class GmailInboxReader
{
    internal const int SnapshotLimit = 500;
    private const string Me = "me";
    private const string FullPrefix = "full:";
    private const string HistoryPrefix = "history:";

    public static async Task<InboxChanges> ReadAsync(HttpClient client, InboxReadRequest request, CancellationToken ct)
    {
        var cursor = request.Cursor;
        if (cursor is null)
        {
            var profile = await GetAsync(client, request, GoogleSdkSession.Gmail.Users.GetProfile(Me), ct)
                ?? throw new AccountProviderException(AccountProviderFailure.Transient);
            return await ReadSnapshotAsync(client, request, HistoryId(profile.HistoryId), 0, null, ct);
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
        throw new AccountProviderException(AccountProviderFailure.CursorExpired);
    }

    private static async Task<InboxChanges> ReadSnapshotAsync(HttpClient client, InboxReadRequest request,
        string historyId, int count, string? pageToken, CancellationToken ct)
    {
        var list = GoogleSdkSession.Gmail.Users.Messages.List(Me);
        list.LabelIds = "INBOX";
        list.MaxResults = request.EntireInbox ? 100 : Math.Min(100, SnapshotLimit - count);
        list.PageToken = pageToken;
        var page = await GetAsync(client, request, list, ct) ?? throw new AccountProviderException(AccountProviderFailure.Transient);
        List<InboxMessage> upserts = [];
        foreach (var entry in page.Messages ?? [])
        {
            if (entry?.Id is not { } id || !IsToken(id))
            {
                if (request.EntireInbox) throw new AccountProviderException(AccountProviderFailure.Incomplete);
                continue;
            }
            if (await GetMessageAsync(client, request, id, ct) is { } message)
            {
                upserts.Add(message);
            }
        }

        count += upserts.Count;
        if (page.NextPageToken is { } next && (request.EntireInbox || count < SnapshotLimit))
        {
            if (!IsToken(next)) throw new AccountProviderException(AccountProviderFailure.Incomplete);
            return new InboxChanges(upserts, [], $"{FullPrefix}{historyId}:{count}:{next}", true, true);
        }
        return new InboxChanges(upserts, [], historyId, false, true);
    }

    private static async Task<InboxChanges> ReadHistoryAsync(HttpClient client, InboxReadRequest request,
        string startHistoryId, string? pageToken, CancellationToken ct)
    {
        if (!ulong.TryParse(startHistoryId, NumberStyles.None, CultureInfo.InvariantCulture, out var start))
        {
            throw new AccountProviderException(AccountProviderFailure.CursorExpired);
        }
        var list = GoogleSdkSession.Gmail.Users.History.List(Me);
        list.StartHistoryId = start;
        list.MaxResults = 100;
        list.PageToken = pageToken;
        var page = await GetAsync(client, request, list, ct, notFound: AccountProviderFailure.CursorExpired)
            ?? throw new AccountProviderException(AccountProviderFailure.CursorExpired);
        HashSet<string> deleted = new(StringComparer.Ordinal);
        HashSet<string> changed = new(StringComparer.Ordinal);
        foreach (var entry in page.History ?? [])
        {
            if (entry is null)
            {
                continue;
            }
            deleted.UnionWith(Ids(entry.MessagesDeleted?.Select(m => m?.Message?.Id)));
            changed.UnionWith(Ids(entry.MessagesAdded?.Select(m => m?.Message?.Id)));
            changed.UnionWith(Ids(entry.LabelsAdded?.Select(m => m?.Message?.Id)));
            changed.UnionWith(Ids(entry.LabelsRemoved?.Select(m => m?.Message?.Id)));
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

        if (page.NextPageToken is { } next)
        {
            if (IsToken(next)) return new InboxChanges(upserts, removed, $"{HistoryPrefix}{startHistoryId}:{next}", true, false);
            if (request.EntireInbox) throw new AccountProviderException(AccountProviderFailure.Incomplete);
        }
        return new InboxChanges(upserts, removed, HistoryId(page.HistoryId), false, false);
    }

    // Returns null when the message no longer exists or has left the Inbox.
    private static async Task<InboxMessage?> GetMessageAsync(HttpClient client, InboxReadRequest request, string id, CancellationToken ct)
    {
        var get = GoogleSdkSession.Gmail.Users.Messages.Get(Me, id);
        get.Format = UsersResource.MessagesResource.GetRequest.FormatEnum.Metadata;
        get.MetadataHeaders = new Google.Apis.Util.Repeatable<string>(["From", "Subject"]);
        if (await GetAsync(client, request, get, ct) is not { } message)
        {
            return null;
        }

        var labels = (message.LabelIds ?? []).ToHashSet(StringComparer.Ordinal);
        if (!labels.Contains("INBOX"))
        {
            return null;
        }

        string? from = null, subject = null;
        foreach (var header in message.Payload?.Headers?.OfType<Google.Apis.Gmail.v1.Data.MessagePartHeader>() ?? [])
        {
            if (string.Equals(header.Name, "From", StringComparison.OrdinalIgnoreCase))
            {
                from ??= header.Value;
            }
            else if (string.Equals(header.Name, "Subject", StringComparison.OrdinalIgnoreCase))
            {
                subject ??= header.Value;
            }
        }

        var received = message.InternalDate is long ms && ms >= 0 && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : DateTimeOffset.UnixEpoch;
        return new InboxMessage(id, InboxText.Clean(from, 256), InboxText.Clean(subject, 512), received,
            !labels.Contains("UNREAD"),
            InboxText.Clean(WebUtility.HtmlDecode(message.Snippet), 1024),
            message.ThreadId is { } threadId && IsToken(threadId) ? threadId : null);
    }

    private static async Task<T?> GetAsync<T>(HttpClient client, InboxReadRequest request,
        Google.Apis.Requests.IClientServiceRequest<T> api, CancellationToken ct, AccountProviderFailure? notFound = null) where T : class
    {
        HttpStatusCode status;
        T? body;
        string error;
        try
        {
            (status, body, error) = await GoogleSdkSession.GetAsync(client, api, request.AccessToken, ct);
        }
        catch (GooglePayloadException)
        {
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }
        if (body is not null)
        {
            return body;
        }
        if (status == HttpStatusCode.NotFound)
        {
            return notFound is { } failure ? throw new AccountProviderException(failure) : null;
        }
        if (status == HttpStatusCode.Forbidden && error.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase))
        {
            throw new AccountProviderException(AccountProviderFailure.Throttled);
        }
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        throw new AccountProviderException(AccountProviderFailure.Transient);
    }

    private static IEnumerable<string> Ids(IEnumerable<string?>? ids) =>
        ids?.OfType<string>().Where(IsToken) ?? [];

    private static string HistoryId(ulong? id) =>
        id?.ToString(CultureInfo.InvariantCulture) ?? throw new AccountProviderException(AccountProviderFailure.Transient);

    private static bool IsHistoryId(string value) =>
        value.Length is > 0 and <= 20 && value.All(char.IsAsciiDigit);

    private static bool IsToken(string value) =>
        value.Length is > 0 and <= 512 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
