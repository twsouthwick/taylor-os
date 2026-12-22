using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace TayOs.Providers.Microsoft.Tests;

[Trait("Category", "Unit")]
public sealed class GraphMailFoldersFeatureTests
{
    private const string Folders = "/v1.0/me/mailFolders";

    [Fact]
    public async Task ListsTopLevelFoldersAcrossPagesWithTheInboxAndUnwatchableFoldersMarked()
    {
        const string next = "https://graph.microsoft.com/v1.0/me/mailFolders?$skiptoken=page2";
        var transport = new Transport(request => (request.RequestUri!.AbsolutePath, request.RequestUri.Query) switch
        {
            (Folders, var q) when q.Contains("skiptoken", StringComparison.Ordinal) => Json(new
            {
                value = new[] { Folder("archive-id", "Archive", children: 2, unread: 0, total: 40) }
            }),
            (Folders, _) => Json(new Dictionary<string, object>
            {
                ["value"] = new[]
                {
                    Folder("inbox-id", "Inbox", unread: 3, total: 10),
                    Folder("junk-id", "Junk Email"),
                    Folder("deleted-id", "Deleted Items")
                },
                ["@odata.nextLink"] = next
            }),
            var (path, _) => WellKnown(path)
        });
        using var client = new HttpClient(transport);
        using var host = MicrosoftTestServices.CreateBuilder().Build();
        var feature = MicrosoftTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        var folders = await feature.ListAsync(null, default);

        Assert.Equal(["inbox-id", "junk-id", "deleted-id", "archive-id"], folders.Select(f => f.Id));
        var inbox = folders[0];
        Assert.Equal((true, false, (int?)3, (int?)10, (string?)null), (inbox.IsInbox, inbox.CanWatch, inbox.UnreadCount, inbox.TotalCount, inbox.ParentId));
        Assert.All(folders.Skip(1).Take(2), f => Assert.False(f.CanWatch));
        Assert.NotNull(folders[1].CannotWatchReason);
        var archive = folders[3];
        Assert.Equal(("Archive", true, true, (string?)null), (archive.DisplayName, archive.CanWatch, archive.HasChildren, archive.ParentId));
        Assert.All(transport.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.Equal(next, transport.Requests[^1].RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task ListsChildFoldersAndGetsOneFolder()
    {
        var transport = new Transport(request => request.RequestUri!.AbsolutePath switch
        {
            Folders + "/archive-id/childFolders" => Json(new { value = new[] { Folder("rules-id", "Receipts", parent: "archive-id", total: 5) } }),
            Folders + "/rules-id" => Json(Folder("rules-id", "Receipts", parent: "archive-id", total: 5)),
            Folders + "/gone-id" => NotFound(),
            var path => WellKnown(path)
        });
        using var client = new HttpClient(transport);
        using var host = MicrosoftTestServices.CreateBuilder().Build();
        var feature = MicrosoftTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        var child = Assert.Single(await feature.ListAsync("archive-id", default));
        Assert.Equal(("rules-id", "Receipts", "archive-id", true, (int?)5), (child.Id, child.DisplayName, child.ParentId, child.CanWatch, child.TotalCount));
        Assert.Equal(child, await feature.GetAsync("rules-id", default));
        Assert.Null(await feature.GetAsync("gone-id", default));
        var select = QueryHelpers.ParseQuery(transport.Requests.First(r => r.RequestUri!.AbsolutePath.EndsWith("/childFolders")).RequestUri!.Query);
        Assert.Contains("parentFolderId", select["$select"].ToString().Split(','));
    }

    [Fact]
    public async Task ReadsEachFolderFromItsOwnDeltaCursorAcrossPages()
    {
        const string next = "https://graph.microsoft.com/v1.0/me/mailFolders/archive-id/messages/delta?$skiptoken=page2";
        const string delta = "https://graph.microsoft.com/v1.0/me/mailFolders/archive-id/messages/delta?$deltatoken=d1";
        var transport = new Transport(request => request.RequestUri!.Query switch
        {
            var q when q.Contains("skiptoken", StringComparison.Ordinal) => Json(new Dictionary<string, object>
            {
                ["value"] = new[] { Message("m2", "Second") },
                ["@odata.deltaLink"] = delta
            }),
            var q when q.Contains("deltatoken", StringComparison.Ordinal) => Json(new Dictionary<string, object>
            {
                ["value"] = new object[] { new Dictionary<string, object> { ["id"] = "m1", ["@removed"] = new { reason = "changed" } } },
                ["@odata.deltaLink"] = delta + "-2"
            }),
            _ => Json(new Dictionary<string, object> { ["value"] = new[] { Message("m1", "First") }, ["@odata.nextLink"] = next })
        });
        using var client = new HttpClient(transport);
        using var host = MicrosoftTestServices.CreateBuilder().Build();
        var feature = MicrosoftTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        var first = await feature.ReadChangesAsync("archive-id", null, default);
        Assert.Equal(("/v1.0/me/mailFolders/archive-id/messages/delta()", true, true),
            (transport.Requests[0].RequestUri!.AbsolutePath, first.HasMore, first.IsFullSnapshot));
        var upsert = Assert.Single(first.Upserts);
        Assert.Equal(("m1", "First"), (upsert.Message.Id, upsert.Message.Subject));
        Assert.Equal(["archive-id"], upsert.FolderIds);

        var second = await feature.ReadChangesAsync("archive-id", first.NextCursor, default);
        Assert.Equal(("m2", false, "delta:" + delta), (Assert.Single(second.Upserts).Message.Id, second.HasMore, second.NextCursor));

        var third = await feature.ReadChangesAsync("archive-id", second.NextCursor, default);
        Assert.Equal(["m1"], third.Removed);
        Assert.False(third.IsFullSnapshot);
        Assert.Empty(third.Upserts);
        Assert.All(transport.Requests, r => Assert.Contains("IdType=\"ImmutableId\"", r.Headers.GetValues("Prefer")));
    }

    [Fact]
    public async Task AFolderThatNoLongerExistsFailsAsNotFound()
    {
        using var client = new HttpClient(new Transport(_ => NotFound()));
        using var host = MicrosoftTestServices.CreateBuilder().Build();
        var feature = MicrosoftTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        var error = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ReadChangesAsync("gone-id", null, default));
        Assert.Equal(AccountProviderFailure.NotFound, error.Failure);
    }

    private static HttpResponseMessage WellKnown(string path) => path switch
    {
        Folders + "/msgfolderroot" => Json(new { id = "root-id" }),
        Folders + "/inbox" => Json(new { id = "inbox-id" }),
        Folders + "/junkemail" => Json(new { id = "junk-id" }),
        Folders + "/deleteditems" => Json(new { id = "deleted-id" }),
        _ => NotFound()
    };

    private static object Folder(string id, string name, string parent = "root-id", int children = 0, int unread = 0, int total = 0) => new
    {
        id, displayName = name, parentFolderId = parent, childFolderCount = children, unreadItemCount = unread, totalItemCount = total
    };

    private static object Message(string id, string subject) => new
    {
        id, subject, receivedDateTime = "2026-12-18T09:00:00Z", isRead = false, bodyPreview = "Preview", conversationId = "thread",
        from = new { emailAddress = new { name = "Ann", address = "ann@example.test" } }
    };

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound)
    {
        Content = new StringContent("""{"error":{"code":"ErrorItemNotFound","message":"The specified object was not found in the store."}}""",
            System.Text.Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json") };

    private sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }
}
