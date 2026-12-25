using System.Net;
using Google.Apis.Gmail.v1.Data;
using Google.Apis.Requests;

namespace TayOs.Provider.Google;

/// <summary>
/// Lists Gmail labels as a folder tree, nested by <c>/</c>, and reads one label's changes with history filtered by that label.
/// It sends only GET requests, built by the Gmail v1 client.
/// </summary>
internal sealed class GmailMailFoldersFeature(IAccountFeatureContext context) : IMailFoldersFeature
{
    public async Task<IReadOnlyList<MailFolder>?> ListTreeAsync(CancellationToken ct) => await ListLabelsAsync(ct);

    public async Task<IReadOnlyList<MailFolder>> ListAsync(string? parentId, CancellationToken ct)
    {
        var all = await ListLabelsAsync(ct);
        return [.. all.Where(f => f.ParentId == parentId)];
    }

    public async Task<MailFolder?> GetAsync(string folderId, CancellationToken ct)
    {
        var all = await ListLabelsAsync(ct);
        return all.FirstOrDefault(f => f.Id == folderId);
    }

    private Task<IReadOnlyList<MailFolder>> ListLabelsAsync(CancellationToken ct) =>
        context.Tokens.ReadWithRetryAsync(token => GmailLabelReader.ListAsync(context.Http, token, ct), ct);

    public string? SentFolderId => "SENT";

    public async Task<MailFolderChanges> ReadChangesAsync(string folderId, string? cursor, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(folderId);
        var (changes, labels) = await context.Tokens.ReadWithRetryAsync(token =>
            GmailInboxReader.ReadAsync(context.Http, new(token, cursor), folderId, ct), ct);
        return new MailFolderChanges(
            [.. changes.Upserts.Select(m => new MailFolderMessage(m, labels.TryGetValue(m.Id, out var l) ? l : [folderId]))],
            changes.Removed, changes.NextCursor, changes.HasMore, changes.IsFullSnapshot)
            { RemovedFromAllFolders = changes.RemovedFromAllFolders };
    }
}

internal static class GmailLabelReader
{
    /// <summary>System labels shown as folders, with their display names and why they can't be watched, if they can't.</summary>
    internal static readonly IReadOnlyDictionary<string, (string Name, string? CannotWatch)> SystemLabels =
        new Dictionary<string, (string, string?)>(StringComparer.Ordinal)
        {
            ["INBOX"] = ("Inbox", null),
            ["STARRED"] = ("Starred", null),
            ["IMPORTANT"] = ("Important", null),
            ["SENT"] = ("Sent", null),
            ["DRAFT"] = ("Drafts", "Drafts aren't synced."),
            ["SPAM"] = ("Spam", "Spam isn't synced."),
            ["TRASH"] = ("Trash", "Trash isn't synced.")
        };

    /// <summary>
    /// Every label shown as a folder. Other system labels, such as UNREAD and the inbox categories, aren't folders. A nested
    /// label's parent is the label named by its path before the last <c>/</c>, when that label exists.
    /// </summary>
    public static async Task<IReadOnlyList<MailFolder>> ListAsync(HttpClient client, string accessToken, CancellationToken ct)
    {
        HttpStatusCode status;
        ListLabelsResponse? body;
        string error;
        try
        {
            (status, body, error) = await GoogleSdkSession.GetAsync(client, GoogleSdkSession.Gmail.Users.Labels.List("me"), accessToken, ct);
        }
        catch (GooglePayloadException)
        {
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }
        if (body is null)
        {
            throw status == HttpStatusCode.Forbidden && error.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase)
                ? new AccountProviderException(AccountProviderFailure.Throttled)
                : status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? new AccountProviderException(AccountProviderFailure.ReconnectRequired)
                    : new AccountProviderException(AccountProviderFailure.Transient);
        }
        return Build(body.Labels ?? []);
    }

    internal static IReadOnlyList<MailFolder> Build(IEnumerable<Label?> labels)
    {
        List<(string Id, string Name, bool System)> shown = [];
        foreach (var label in labels)
        {
            if (label?.Id is not { Length: > 0 and <= 512 } id || label.Name is not { Length: > 0 } name)
            {
                continue;
            }
            if (string.Equals(label.Type, "system", StringComparison.OrdinalIgnoreCase))
            {
                if (SystemLabels.ContainsKey(id)) shown.Add((id, name, true));
            }
            else
            {
                shown.Add((id, name, false));
            }
        }

        var byName = shown.Where(l => !l.System).GroupBy(l => l.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
        var parents = new Dictionary<string, (string? Parent, string Display)>(StringComparer.Ordinal);
        foreach (var (id, name, system) in shown)
        {
            if (system)
            {
                parents[id] = (null, SystemLabels[id].Name);
                continue;
            }
            var slash = name.LastIndexOf('/');
            parents[id] = slash > 0 && slash < name.Length - 1 && byName.TryGetValue(name[..slash], out var parent) && parent != id
                ? (parent, name[(slash + 1)..])
                : (null, name);
        }

        var withChildren = parents.Values.Select(p => p.Parent).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return [.. shown.Select(l =>
        {
            var (parent, display) = parents[l.Id];
            return new MailFolder(l.Id, InboxText.Clean(display, 256), parent, withChildren.Contains(l.Id),
                IsInbox: l.Id == GmailInboxReader.Inbox,
                CannotWatchReason: l.System ? SystemLabels[l.Id].CannotWatch : null);
        })];
    }
}
