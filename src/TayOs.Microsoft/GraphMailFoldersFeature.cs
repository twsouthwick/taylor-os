using System.Net;
using System.Text.Json;
using Microsoft.Kiota.Abstractions;

namespace TayOs.Providers.Microsoft;

/// <summary>
/// Lists Outlook mail folders and reads one folder's delta. It sends only GET requests, built by the Graph SDK, to Graph's
/// mail folder APIs.
/// </summary>
internal sealed class GraphMailFoldersFeature(IAccountFeatureContext context, TimeProvider time) : IMailFoldersFeature
{
    public Task<IReadOnlyList<MailFolder>> ListAsync(string? parentId, CancellationToken ct) =>
        context.Tokens.ReadWithRetryAsync(token => GraphMailFolderReader.ListAsync(context.Http, token, parentId, ct), ct);

    public Task<MailFolder?> GetAsync(string folderId, CancellationToken ct) =>
        context.Tokens.ReadWithRetryAsync(token => GraphMailFolderReader.GetAsync(context.Http, token, folderId, ct), ct);

    // Graph accepts the well-known name wherever a folder ID is expected.
    public string? SentFolderId => "sentitems";

    public async Task<MailFolderChanges> ReadChangesAsync(string folderId, string? cursor, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(folderId);
        var changes = await context.Tokens.ReadWithRetryAsync(token =>
            GraphInboxReader.ReadAsync(context.Http, new(token, cursor), folderId, time, ct), ct);
        // An Outlook message is in exactly one folder, so a message read from this folder's delta is only in this folder.
        IReadOnlyList<string> folders = [folderId];
        return new MailFolderChanges([.. changes.Upserts.Select(m => new MailFolderMessage(m, folders))], changes.Removed,
            changes.NextCursor, changes.HasMore, changes.IsFullSnapshot);
    }
}

internal static class GraphMailFolderReader
{
    internal static readonly string[] Fields =
        ["id", "displayName", "parentFolderId", "childFolderCount", "unreadItemCount", "totalItemCount"];

    /// <summary>Well-known folders that can't be watched, with the reason shown for them.</summary>
    internal static readonly (string Name, string Reason)[] Unwatchable =
    [
        ("junkemail", "Junk email isn't synced."),
        ("deleteditems", "Deleted items aren't synced.")
    ];

    internal const int MaxPages = 20;

    public static async Task<IReadOnlyList<MailFolder>> ListAsync(HttpClient client, string accessToken, string? parentId,
        CancellationToken ct)
    {
        var graph = new GraphSdkSession(client, accessToken);
        var known = await WellKnownAsync(graph, ct);
        var request = parentId is null
            ? graph.Client.Me.MailFolders.ToGetRequestInformation(config =>
            {
                config.QueryParameters.Select = Fields;
                config.QueryParameters.Top = 100;
            })
            : graph.Client.Me.MailFolders[parentId].ChildFolders.ToGetRequestInformation(config =>
            {
                config.QueryParameters.Select = Fields;
                config.QueryParameters.Top = 100;
            });

        List<MailFolder> folders = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (var page = 0; page < MaxPages; page++)
        {
            using var body = await SendAsync(graph, request, ct)
                ?? throw new AccountProviderException(parentId is null ? AccountProviderFailure.Transient : AccountProviderFailure.NotFound);
            var root = body.RootElement;
            if (!root.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
            foreach (var item in values.EnumerateArray())
            {
                if (Read(item, known) is { } folder && seen.Add(folder.Id))
                {
                    folders.Add(folder);
                }
            }
            if (ProviderResponses.ReadString(root, "@odata.nextLink") is not { } next)
            {
                return folders;
            }
            // Never send the delegated token anywhere except Graph.
            if (!Uri.TryCreate(next, UriKind.Absolute, out var uri) || !GraphSdkSession.IsGraphEndpoint(uri))
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
            request = GraphSdkSession.Get(uri);
        }
        throw new AccountProviderException(AccountProviderFailure.Incomplete);
    }

    public static async Task<MailFolder?> GetAsync(HttpClient client, string accessToken, string folderId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(folderId);
        var graph = new GraphSdkSession(client, accessToken);
        var known = await WellKnownAsync(graph, ct);
        using var body = await SendAsync(graph, graph.Client.Me.MailFolders[folderId].ToGetRequestInformation(config =>
            config.QueryParameters.Select = Fields), ct);
        return body is null ? null : Read(body.RootElement, known);
    }

    // The IDs of the root, the Inbox and the folders that can't be watched. Graph v1.0 doesn't mark well-known folders in listings.
    private static async Task<Dictionary<string, string>> WellKnownAsync(GraphSdkSession graph, CancellationToken ct)
    {
        Dictionary<string, string> known = new(StringComparer.Ordinal);
        foreach (var name in Unwatchable.Select(u => u.Name).Prepend("inbox").Prepend("msgfolderroot"))
        {
            using var body = await SendAsync(graph, graph.Client.Me.MailFolders[name].ToGetRequestInformation(config =>
                config.QueryParameters.Select = ["id"]), ct);
            if (body is not null && ProviderResponses.ReadString(body.RootElement, "id") is { Length: > 0 } id)
            {
                known.TryAdd(id, name);
            }
        }
        return known;
    }

    // Returns null for 404; maps other failures like the Inbox reader.
    private static async Task<JsonDocument?> SendAsync(GraphSdkSession graph, RequestInformation request, CancellationToken ct)
    {
        HttpStatusCode status;
        JsonDocument? body;
        using (var response = await graph.SendRawAsync(request, ct))
        {
            (status, body) = await InboxReaderHttp.ReadAsync(response, ct);
        }
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            body?.Dispose();
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        if (status is HttpStatusCode.NotFound)
        {
            body?.Dispose();
            return null;
        }
        if ((int)status is < 200 or > 299 || body is null)
        {
            body?.Dispose();
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }
        return body;
    }

    private static MailFolder? Read(JsonElement item, IReadOnlyDictionary<string, string> known)
    {
        if (ProviderResponses.ReadString(item, "id") is not { Length: > 0 and <= 512 } id)
        {
            return null;
        }
        known.TryGetValue(id, out var wellKnown);
        var name = InboxText.Clean(ProviderResponses.ReadString(item, "displayName"), 256);
        // Top-level folders are children of the hidden root, which the tree doesn't show.
        var parent = ProviderResponses.ReadString(item, "parentFolderId") is { Length: > 0 and <= 512 } p
            && !(known.TryGetValue(p, out var parentName) && parentName == "msgfolderroot") ? p : null;
        return new MailFolder(id, name.Length == 0 ? id : name, parent, Count(item, "childFolderCount") > 0,
            IsInbox: wellKnown == "inbox",
            CannotWatchReason: Unwatchable.FirstOrDefault(u => u.Name == wellKnown).Reason,
            UnreadCount: Count(item, "unreadItemCount"), TotalCount: Count(item, "totalItemCount"));
    }

    private static int? Count(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count)
            && count >= 0 ? count : null;
}
