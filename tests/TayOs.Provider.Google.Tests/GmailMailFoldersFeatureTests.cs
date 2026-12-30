using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Provider.Google.Tests;

[Trait("Category", "Unit")]
public sealed class GmailMailFoldersFeatureTests
{
    [Fact]
    public async Task ListsLabelsAsAFolderTreeNestedBySlash()
    {
        // Arrange
        var transport = LabelTreeTransport();
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        // Act
        var top = await feature.ListAsync(null, default);

        // Assert
        Assert.Equal(["INBOX", "SENT", "SPAM", "TRASH", "Label_1", "Label_4"], top.Select(f => f.Id));
        Assert.Equal(["Inbox", "Sent", "Spam", "Trash", "Work", "Orphan/Child"], top.Select(f => f.DisplayName));
        Assert.True(top[0].IsInbox);
        Assert.Equal([false, true, false, false, true, true], top.Select(f => f.CanWatch));
        Assert.NotNull(top[2].CannotWatchReason);
        Assert.True(top[4].HasChildren);
        AssertOnlyLabelReads(transport);
    }

    [Theory]
    [InlineData("Label_1", "Label_2", "Receipts", true)]
    [InlineData("Label_2", "Label_3", "2026", false)]
    public async Task ListingALabelReturnsItsNestedChildren(string parentId, string id, string displayName, bool hasChildren)
    {
        // Arrange
        var transport = LabelTreeTransport();
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        // Act
        var children = await feature.ListAsync(parentId, default);

        // Assert
        var child = Assert.Single(children);
        Assert.Equal((id, displayName, parentId, hasChildren), (child.Id, child.DisplayName, child.ParentId, child.HasChildren));
        AssertOnlyLabelReads(transport);
    }

    [Theory]
    [InlineData("Label_2", "Receipts")]
    [InlineData("Label_9", null)]
    public async Task GettingAFolderFindsOnlyAnExistingLabel(string id, string? displayName)
    {
        // Arrange
        var transport = LabelTreeTransport();
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        // Act
        var folder = await feature.GetAsync(id, default);

        // Assert
        Assert.Equal(displayName, folder?.DisplayName);
        AssertOnlyLabelReads(transport);
    }

    [Fact]
    public async Task ColdTreeSnapshotLoadsAllLevelsInOneLabelRequest()
    {
        // Arrange
        var transport = new ScriptedHttpHandler(_ => Json(new
        {
            labels = new[]
            {
                new { id = "Label_1", name = "Work", type = "user" },
                new { id = "Label_2", name = "Work/Receipts", type = "user" },
                new { id = "Label_3", name = "Work/Receipts/2026", type = "user" },
                new { id = "Label_4", name = "Work/Alerts", type = "user" }
            }
        }));
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        // Act
        var tree = await feature.ListTreeAsync(default);

        // Assert
        Assert.NotNull(tree);
        Assert.Equal([("Label_1", null), ("Label_2", "Label_1"), ("Label_3", "Label_2"), ("Label_4", "Label_1")],
            tree.Select(folder => (folder.Id, folder.ParentId)));
        var request = Assert.Single(transport.Requests);
        Assert.Equal((HttpMethod.Get, "/gmail/v1/users/me/labels"), (request.Method, request.RequestUri!.AbsolutePath));
    }

    [Fact]
    public async Task AFolderSnapshotReadsTheFirstPageOfThatLabel()
    {
        // Arrange
        var transport = new ScriptedHttpHandler(RespondToLabelReads);
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        // Act
        var first = await feature.ReadChangesAsync("Label_1", null, default);

        // Assert
        var g1 = Assert.Single(first.Upserts);
        Assert.Equal(("g1", false), (g1.Message.Id, g1.Message.IsRead));
        Assert.Equal(["INBOX", "Label_1", "UNREAD"], g1.FolderIds.Order());
        Assert.Equal((true, true, "full:100:1:p2"), (first.HasMore, first.IsFullSnapshot, first.NextCursor));
        Assert.All(transport.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task AFolderSnapshotContinuesFromItsPageCursorToTheHistoryCursor()
    {
        // Arrange
        var transport = new ScriptedHttpHandler(RespondToLabelReads);
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        // Act
        var second = await feature.ReadChangesAsync("Label_1", "full:100:1:p2", default);

        // Assert
        Assert.Equal(["g2"], second.Upserts.Select(u => u.Message.Id));
        Assert.Equal(("100", false), (second.NextCursor, second.HasMore));
        Assert.All(transport.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task FolderHistoryIsFilteredByThatLabelAndReportsMessagesThatLeftIt()
    {
        // Arrange
        // g1 lost the label, so history reports it removed from this folder; g3 gained it.
        var transport = new ScriptedHttpHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/messages/g1", StringComparison.Ordinal)
            ? Json(Metadata("g1", "INBOX")) : RespondToLabelReads(request));
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        // Act
        var history = await feature.ReadChangesAsync("Label_1", "100", default);

        // Assert
        var g3 = Assert.Single(history.Upserts);
        Assert.Equal(["Label_1", "Label_2"], g3.FolderIds.Order());
        Assert.Equal(["g1"], history.Removed);
        Assert.Equal(("130", false), (history.NextCursor, history.IsFullSnapshot));
        Assert.All(transport.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task AMissingLabelFailsAsNotFound()
    {
        // Arrange
        var transport = MissingLabelTransport();
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ReadChangesAsync("Label_9", null, default));

        // Assert
        Assert.Equal(AccountProviderFailure.NotFound, error.Failure);
    }

    [Fact]
    public async Task TheInboxHistoryIsNotFilteredByALabel()
    {
        // Arrange
        var transport = MissingLabelTransport();
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var inbox = GoogleTestServices.Bind<IInboxChangesFeature>(host.Services, client);

        // Act
        await inbox.ReadChangesAsync("100", entireInbox: false, default);

        // Assert
        Assert.False(QueryHelpers.ParseQuery(transport.Requests[^1].RequestUri!.Query).ContainsKey("labelId"));
    }

    [Theory]
    [InlineData("TRASH")]
    [InlineData("SPAM")]
    public async Task FolderHistoryDoesNotRestoreExcludedMailThatRetainsWatchedLabels(string excludedLabel)
    {
        // Arrange
        var transport = ExcludedMailTransport(excludedLabel);
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var folders = GoogleTestServices.Bind<IMailFoldersFeature>(host.Services, client);

        // Act
        var watched = await folders.ReadChangesAsync("Label_1", "100", default);

        // Assert
        Assert.Empty(watched.Upserts);
        Assert.Equal(["moved"], watched.Removed);
        Assert.Equal(["moved"], watched.RemovedFromAllFolders);
        Assert.All(transport.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Theory]
    [InlineData("TRASH")]
    [InlineData("SPAM")]
    public async Task InboxHistoryDoesNotRestoreExcludedMailThatRetainsWatchedLabels(string excludedLabel)
    {
        // Arrange
        var transport = ExcludedMailTransport(excludedLabel);
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var inbox = GoogleTestServices.Bind<IInboxChangesFeature>(host.Services, client);

        // Act
        var inboxChanges = await inbox.ReadChangesAsync("100", entireInbox: false, default);

        // Assert
        Assert.Empty(inboxChanges.Upserts);
        Assert.Equal(["moved"], inboxChanges.RemovedFromAllFolders);
        Assert.All(transport.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    private static ScriptedHttpHandler LabelTreeTransport() => new(_ => Json(new
    {
        labels = new object[]
        {
            new { id = "INBOX", name = "INBOX", type = "system" },
            new { id = "SENT", name = "SENT", type = "system" },
            new { id = "SPAM", name = "SPAM", type = "system" },
            new { id = "TRASH", name = "TRASH", type = "system" },
            new { id = "UNREAD", name = "UNREAD", type = "system" },
            new { id = "CATEGORY_SOCIAL", name = "CATEGORY_SOCIAL", type = "system" },
            new { id = "Label_1", name = "Work", type = "user" },
            new { id = "Label_2", name = "Work/Receipts", type = "user" },
            new { id = "Label_3", name = "Work/Receipts/2026", type = "user" },
            new { id = "Label_4", name = "Orphan/Child", type = "user" }
        }
    }));

    private static void AssertOnlyLabelReads(ScriptedHttpHandler transport)
    {
        Assert.NotEmpty(transport.Requests);
        Assert.All(transport.Requests, r => Assert.Equal((HttpMethod.Get, "/gmail/v1/users/me/labels"), (r.Method, r.RequestUri!.AbsolutePath)));
    }

    private static HttpResponseMessage RespondToLabelReads(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath[("/gmail/v1/users/me/".Length)..];
        var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
        return path switch
        {
            "labels/Label_1" => Json(new { id = "Label_1", name = "Work", type = "user" }),
            "profile" => Json(new { historyId = "100" }),
            "messages" when query["labelIds"] == "Label_1" && query.ContainsKey("pageToken") =>
                Json(new { messages = new[] { new { id = "g2" } } }),
            "messages" when query["labelIds"] == "Label_1" => Json(new { messages = new[] { new { id = "g1" } }, nextPageToken = "p2" }),
            "history" when query["labelId"] == "Label_1" && query["startHistoryId"] == "100" => Json(new
            {
                historyId = "130",
                history = new object[]
                {
                    new { labelsRemoved = new[] { new { message = new { id = "g1" } } } },
                    new { labelsAdded = new[] { new { message = new { id = "g3" } } } }
                }
            }),
            "messages/g1" => Json(Metadata("g1", "Label_1", "INBOX", "UNREAD")),
            "messages/g2" => Json(Metadata("g2", "Label_1")),
            "messages/g3" => Json(Metadata("g3", "Label_1", "Label_2")),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
        };
    }

    private static ScriptedHttpHandler MissingLabelTransport() => new(request => request.RequestUri!.AbsolutePath switch
    {
        "/gmail/v1/users/me/history" => Json(new { historyId = "101" }),
        _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
    });

    private static ScriptedHttpHandler ExcludedMailTransport(string excludedLabel) => new(request => request.RequestUri!.AbsolutePath switch
    {
        "/gmail/v1/users/me/history" => Json(new
        {
            historyId = "101",
            history = new[] { new { labelsAdded = new[] { new { message = new { id = "moved" } } } } }
        }),
        "/gmail/v1/users/me/messages/moved" => Json(Metadata("moved", "INBOX", "Label_1", "Label_2", excludedLabel)),
        _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
    });

    private static object Metadata(string id, params string[] labels) => new
    {
        id, threadId = $"thread-{id}", labelIds = labels, snippet = "Hi", internalDate = "1764579600000",
        payload = new { headers = new[] { new { name = "From", value = "Ann <ann@example.test>" }, new { name = "Subject", value = "Hello" } } }
    };

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json") };

}
