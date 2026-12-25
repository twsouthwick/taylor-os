using System.Globalization;
using System.Net;
using Google.Apis.Gmail.v1;
using Google.Apis.Gmail.v1.Data;
using Google.Apis.Requests;
using Google.Apis.Util;

namespace TayOs.Provider.Google;

internal sealed class GmailInboxChangesFeature(IAccountFeatureContext context) : IInboxChangesFeature
{
    public Task<InboxChanges> ReadChangesAsync(string? cursor, bool entireInbox, CancellationToken ct) =>
        context.Tokens.ReadWithRetryAsync(token => GmailInboxReader.ReadAsync(context.Http, new(token, cursor, entireInbox), ct), ct);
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

    internal const string Inbox = "INBOX";

    public static async Task<InboxChanges> ReadAsync(HttpClient client, InboxReadRequest request, CancellationToken ct) =>
        (await ReadAsync(client, request, Inbox, ct)).Changes;

    /// <summary>
    /// Reads one page of <paramref name="label"/>'s changes, with the labels of each upserted message. A snapshot of a label
    /// that doesn't exist fails with <see cref="AccountProviderFailure.NotFound"/>.
    /// </summary>
    public static async Task<(InboxChanges Changes, IReadOnlyDictionary<string, IReadOnlyList<string>> Labels)> ReadAsync(
        HttpClient client, InboxReadRequest request, string label, CancellationToken ct)
    {
        Dictionary<string, IReadOnlyList<string>> labels = new(StringComparer.Ordinal);
        var changes = await ReadAsync(client, request, label, labels, ct);
        return (changes, labels);
    }

    private static async Task<InboxChanges> ReadAsync(HttpClient client, InboxReadRequest request, string label,
        Dictionary<string, IReadOnlyList<string>> labels, CancellationToken ct)
    {
        var cursor = request.Cursor;
        if (cursor is null)
        {
            if (label != Inbox && await GetAsync(client, request, GoogleSdkSession.Gmail.Users.Labels.Get(Me, label), ct) is null)
            {
                throw new AccountProviderException(AccountProviderFailure.NotFound);
            }
            var profile = await GetAsync(client, request, GoogleSdkSession.Gmail.Users.GetProfile(Me), ct)
                ?? throw new AccountProviderException(AccountProviderFailure.Transient);
            return await ReadSnapshotAsync(client, request, label, labels, HistoryId(profile.HistoryId), 0, null, ct);
        }

        var parts = cursor.Split(':');
        if (cursor.StartsWith(FullPrefix, StringComparison.Ordinal) && parts.Length == 4 && IsHistoryId(parts[1])
            && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count) && IsToken(parts[3]))
        {
            return await ReadSnapshotAsync(client, request, label, labels, parts[1], count, parts[3], ct);
        }
        if (cursor.StartsWith(HistoryPrefix, StringComparison.Ordinal) && parts.Length == 3 && IsHistoryId(parts[1]) && IsToken(parts[2]))
        {
            return await ReadHistoryAsync(client, request, label, labels, parts[1], parts[2], ct);
        }
        if (IsHistoryId(cursor))
        {
            return await ReadHistoryAsync(client, request, label, labels, cursor, null, ct);
        }
        throw new AccountProviderException(AccountProviderFailure.CursorExpired);
    }

    private static async Task<InboxChanges> ReadSnapshotAsync(HttpClient client, InboxReadRequest request, string label,
        Dictionary<string, IReadOnlyList<string>> labels, string historyId, int count, string? pageToken, CancellationToken ct)
    {
        var list = GoogleSdkSession.Gmail.Users.Messages.List(Me);
        list.LabelIds = label;
        list.MaxResults = request.EntireInbox ? 100 : Math.Min(100, SnapshotLimit - count);
        list.PageToken = pageToken;
        var page = await GetAsync(client, request, list, ct) ?? throw new AccountProviderException(AccountProviderFailure.Transient);
        List<InboxMessage> upserts = [];
        HashSet<string> excluded = new(StringComparer.Ordinal);
        foreach (var entry in page.Messages ?? [])
        {
            if (entry?.Id is not { } id || !IsToken(id))
            {
                if (request.EntireInbox) throw new AccountProviderException(AccountProviderFailure.Incomplete);
                continue;
            }
            if (await GetMessageAsync(client, request, id, label, labels, excluded, ct) is { } message)
            {
                upserts.Add(message);
            }
        }

        count += upserts.Count;
        if (page.NextPageToken is { } next && (request.EntireInbox || count < SnapshotLimit))
        {
            if (!IsToken(next)) throw new AccountProviderException(AccountProviderFailure.Incomplete);
            return new InboxChanges(upserts, [], $"{FullPrefix}{historyId}:{count}:{next}", true, true)
                { RemovedFromAllFolders = [.. excluded] };
        }
        return new InboxChanges(upserts, [], historyId, false, true) { RemovedFromAllFolders = [.. excluded] };
    }

    private static async Task<InboxChanges> ReadHistoryAsync(HttpClient client, InboxReadRequest request, string label,
        Dictionary<string, IReadOnlyList<string>> labels, string startHistoryId, string? pageToken, CancellationToken ct)
    {
        if (!ulong.TryParse(startHistoryId, NumberStyles.None, CultureInfo.InvariantCulture, out var start))
        {
            throw new AccountProviderException(AccountProviderFailure.CursorExpired);
        }
        var list = GoogleSdkSession.Gmail.Users.History.List(Me);
        list.StartHistoryId = start;
        if (label != Inbox)
        {
            // Only changes to messages carrying the label. The Inbox keeps its unfiltered read.
            list.LabelId = label;
        }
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
        HashSet<string> excluded = new(deleted, StringComparer.Ordinal);
        foreach (var id in changed.Where(id => !deleted.Contains(id)))
        {
            if (await GetMessageAsync(client, request, id, label, labels, excluded, ct) is { } message)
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
            if (IsToken(next)) return new InboxChanges(upserts, removed, $"{HistoryPrefix}{startHistoryId}:{next}", true, false)
                { RemovedFromAllFolders = [.. excluded] };
            if (request.EntireInbox) throw new AccountProviderException(AccountProviderFailure.Incomplete);
        }
        return new InboxChanges(upserts, removed, HistoryId(page.HistoryId), false, false) { RemovedFromAllFolders = [.. excluded] };
    }

    // Trash and spam can retain watched labels. Treat them as removals from the whole local index.
    private static async Task<InboxMessage?> GetMessageAsync(HttpClient client, InboxReadRequest request, string id, string label,
        Dictionary<string, IReadOnlyList<string>> labels, HashSet<string> excluded, CancellationToken ct)
    {
        var get = GoogleSdkSession.Gmail.Users.Messages.Get(Me, id);
        get.Format = UsersResource.MessagesResource.GetRequest.FormatEnum.Metadata;
        get.MetadataHeaders = new Repeatable<string>(["From", "Subject"]);
        if (await GetAsync(client, request, get, ct) is not { } message)
        {
            return null;
        }

        var messageLabels = (message.LabelIds ?? []).OfType<string>().Where(IsToken).ToHashSet(StringComparer.Ordinal);
        if (messageLabels.Contains("TRASH") || messageLabels.Contains("SPAM"))
        {
            excluded.Add(id);
            return null;
        }
        if (!messageLabels.Contains(label))
        {
            return null;
        }
        labels[id] = [.. messageLabels];

        string? from = null, subject = null;
        foreach (var header in message.Payload?.Headers?.OfType<MessagePartHeader>() ?? [])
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
            !messageLabels.Contains("UNREAD"),
            InboxText.Clean(WebUtility.HtmlDecode(message.Snippet), 1024),
            message.ThreadId is { } threadId && IsToken(threadId) ? threadId : null);
    }

    private static async Task<T?> GetAsync<T>(HttpClient client, InboxReadRequest request,
        IClientServiceRequest<T> api, CancellationToken ct, AccountProviderFailure? notFound = null) where T : class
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
