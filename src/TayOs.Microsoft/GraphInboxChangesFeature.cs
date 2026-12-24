using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Kiota.Abstractions;

namespace TayOs.Providers.Microsoft;

internal sealed class GraphInboxChangesFeature(IAccountFeatureContext context, TimeProvider time) : IInboxChangesFeature
{
    public Task<InboxChanges> ReadChangesAsync(string? cursor, bool entireInbox, CancellationToken ct) =>
        context.Tokens.ReadWithRetryAsync(token => GraphInboxReader.ReadAsync(context.Http, new(token, cursor, entireInbox), time, ct), ct);
}

// Inbox readers only send GET requests, built by the provider's SDK, to the provider's mail APIs. Taylor OS state such as
// "handled" never reaches the provider, and the readers have no code path that writes mail.
/// <summary>
/// Reads the Outlook Inbox with Microsoft Graph delta queries through the Graph SDK. Cursors are the provider's own
/// next and delta links, so cursors stored before the SDK keep working.
/// </summary>
internal static class GraphInboxReader
{
    internal static readonly string[] Fields = ["subject", "from", "receivedDateTime", "isRead", "bodyPreview", "conversationId"];

    /// <summary>A snapshot covers this window so a large Inbox still finishes; the delta link then tracks later changes.</summary>
    internal static readonly TimeSpan SnapshotWindow = TimeSpan.FromDays(30);

    internal static RequestInformation InitialRequest(GraphSdkSession graph, DateTimeOffset now, bool entireInbox = false,
        string folderId = "inbox") =>
        graph.Client.Me.MailFolders[folderId].Messages.Delta.ToGetRequestInformation(config =>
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

    public static Task<InboxChanges> ReadAsync(HttpClient client, InboxReadRequest request, TimeProvider time, CancellationToken ct) =>
        ReadAsync(client, request, "inbox", time, ct);

    /// <summary>
    /// Reads one page of <paramref name="folderId"/>'s delta. A snapshot of a folder that doesn't exist fails with
    /// <see cref="AccountProviderFailure.NotFound"/>; the Inbox always exists.
    /// </summary>
    public static async Task<InboxChanges> ReadAsync(HttpClient client, InboxReadRequest request, string folderId, TimeProvider time,
        CancellationToken ct)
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
            page = InitialRequest(graph, time.GetUtcNow(), request.EntireInbox, folderId);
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
            if (status is HttpStatusCode.NotFound && folderId != "inbox"
                && InboxReaderHttp.ErrorText(body).Contains("ErrorItemNotFound", StringComparison.OrdinalIgnoreCase))
            {
                throw new AccountProviderException(AccountProviderFailure.NotFound);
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
                    if (ProviderResponses.ReadString(item, "id") is not { Length: > 0 and <= 512 } id)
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
                        InboxText.Clean(ProviderResponses.ReadString(item, "subject"), 512),
                        DateTimeOffset.TryParse(ProviderResponses.ReadString(item, "receivedDateTime"), CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal, out var received) ? received : DateTimeOffset.UnixEpoch,
                        item.TryGetProperty("isRead", out var read) && read.ValueKind == JsonValueKind.True,
                        InboxText.Clean(ProviderResponses.ReadString(item, "bodyPreview"), 1024),
                        ThreadId(ProviderResponses.ReadString(item, "conversationId"))));
                }
            }
            else if (request.EntireInbox)
            {
                throw new AccountProviderException(AccountProviderFailure.Incomplete);
            }

            if (ProviderResponses.ReadString(root, "@odata.nextLink") is { } next)
            {
                return new InboxChanges(upserts, removed, (full ? FullPrefix : DeltaPrefix) + next, true, full);
            }
            if (ProviderResponses.ReadString(root, "@odata.deltaLink") is { } delta)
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
        var email = InboxText.Clean(ProviderResponses.ReadString(address, "address"), 254);
        // The stored sender is at most 256 characters, so the name gets whatever "name <email>" leaves.
        var name = InboxText.Clean(ProviderResponses.ReadString(address, "name"), Math.Max(0, 256 - email.Length - 3));
        return name.Length == 0 || name == email ? email : email.Length == 0
            ? InboxText.Clean(ProviderResponses.ReadString(address, "name"), 256) : $"{name} <{email}>";
    }
}
