using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Provider.Google.Tests;

[Trait("Category", "Unit")]
public sealed class GmailReaderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GmailConversationReadsAllFoldersAndOnlyFetchesExtraPartsThatAreBodyText(bool standardBase64)
    {
        // Arrange
        const string end = "\u083F Reply to the archived discussion!";
        const string html = "<p>HTML note</p>";
        var transport = new ScriptedHttpHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/gmail/v1/users/me/threads/one" => Json(new
            {
                id = "one",
                messages = new[]
                {
                    new { id = "html", threadId = "one", internalDate = "3000", labelIds = new[] { "INBOX" }, payload = (object)new { mimeType = "text/html", body = Data(html) } },
                    new { id = "inbox", threadId = "one", internalDate = "2000", labelIds = new[] { "INBOX" }, payload = Plain("Inbox note") },
                    new { id = "sent", threadId = "one", internalDate = "1000", labelIds = new[] { "SENT" }, payload = (object)new
                    {
                        mimeType = "multipart/mixed", parts = new object[]
                        {
                            new { mimeType = "text/plain", body = new { size = Encoding.UTF8.GetByteCount(end), attachmentId = "inline-body" } },
                            new { mimeType = "text/plain", filename = "secret.txt", body = new { attachmentId = "file" } },
                            new { mimeType = "image/png", body = new { attachmentId = "tracking-image" } }
                        }
                    } }
                }
            }),
            "/gmail/v1/users/me/messages/sent/attachments/inline-body" => Json(Data(end)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        using var client = new HttpClient(transport);
        var builder = GoogleTestServices.CreateBuilder();
        var converted = new List<string>();
        builder.Services.AddSingleton<IHtmlToText>(new HtmlToText(value =>
        {
            converted.Add(value);
            return "HTML note";
        }));
        using var host = builder.Build();
        var feature = GoogleTestServices.Bind<IConversationFeature>(host.Services, client);
        var thread = new TriageThread("t:one", "one", [new("inbox", 0, null)]);

        // Act
        var result = await feature.ReadAsync(thread, _ => Task.CompletedTask, default);

        // Assert
        Assert.Equal(["sent", "inbox", "html"], result.Select(m => m.Id));
        Assert.NotEmpty(converted);
        Assert.All(converted, value => Assert.Equal(html, value));
        Assert.Equal(end, result[0].Body.Trim());
        Assert.Equal("Inbox note", result[1].Body);
        Assert.Equal("HTML note", result[2].Body);
        var query = QueryHelpers.ParseQuery(transport.Requests[0].RequestUri!.Query);
        Assert.True(!query.TryGetValue("format", out var format) || format == "full"); // Gmail's default is full.
        Assert.Equal(2, transport.Requests.Count);
        Assert.All(transport.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));

        object Plain(string value) => new { mimeType = "text/plain", body = Data(value) };
        object Data(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            return new { data = standardBase64 ? Convert.ToBase64String(bytes) : WebEncoders.Base64UrlEncode(bytes), size = bytes.Length };
        }
    }

    [Fact]
    public async Task GmailConversationRejectsDecodedLengthThatDoesNotMatchPartSize()
    {
        // Arrange
        var transport = new ScriptedHttpHandler(_ => Json(new
        {
            id = "one",
            messages = new[]
            {
                new { id = "g1", threadId = "one", internalDate = "1000", payload = new
                {
                    mimeType = "text/plain", body = new { data = "SGk", size = 3 }
                } }
            }
        }));
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IConversationFeature>(host.Services, client);
        var thread = new TriageThread("t:one", "one", [new("g1", 0, null)]);

        // Act
        var failure = await Assert.ThrowsAsync<AccountProviderException>(() =>
            feature.ReadAsync(thread, _ => Task.CompletedTask, default));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, failure.Failure);
    }

    [Fact]
    public async Task GmailReaderTakesAnInboxSnapshotWithReadOnlyRequests()
    {
        // Arrange
        var transport = new ScriptedHttpHandler(RespondToInboxReads);
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IInboxChangesFeature>(host.Services, client);

        // Act
        var snapshot = await feature.ReadChangesAsync(null, entireInbox: false, default);

        // Assert
        var message = Assert.Single(snapshot.Upserts);
        Assert.Equal(("g1", "Ann <ann@example.test>", "Tom & Jerry", false, "Hi & bye", "thread-g1"),
            (message.Id, message.Sender, message.Subject, message.IsRead, message.Preview, message.ConversationId));
        Assert.Equal(("100", false, true), (snapshot.NextCursor, snapshot.HasMore, snapshot.IsFullSnapshot));
        Assert.All(transport.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task GmailHistoryReportsAddedAndRemovedInboxMessagesWithReadOnlyRequests()
    {
        // Arrange
        // History reads see g1 leave the Inbox.
        var transport = new ScriptedHttpHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/messages/g1", StringComparison.Ordinal)
            ? Json(Metadata("g1", "ARCHIVE")) : RespondToInboxReads(request));
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IInboxChangesFeature>(host.Services, client);

        // Act
        var history = await feature.ReadChangesAsync("100", entireInbox: false, default);

        // Assert
        Assert.Equal(["g2"], history.Upserts.Select(m => m.Id));
        Assert.Equal(["g1", "g3"], history.Removed.Order());
        Assert.Equal(("120", false, false), (history.NextCursor, history.HasMore, history.IsFullSnapshot));
        Assert.All(transport.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task AnExpiredGmailHistoryCursorFailsWithReadOnlyRequests()
    {
        // Arrange
        var transport = new ScriptedHttpHandler(RespondToInboxReads);
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IInboxChangesFeature>(host.Services, client);

        // Act
        var expired = await Assert.ThrowsAsync<AccountProviderException>(() =>
            feature.ReadChangesAsync("5", entireInbox: false, default));

        // Assert
        Assert.Equal(AccountProviderFailure.CursorExpired, expired.Failure);
        Assert.All(transport.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task GmailMessageReadsSelectOnlyMetadataHeaders()
    {
        // Arrange
        var transport = new ScriptedHttpHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/gmail/v1/users/me/history" => Json(new { historyId = "101", history = new[] { new { messagesAdded = new[] { new { message = new { id = "g1" } } } } } }),
            _ => Json(Metadata("g1", "INBOX"))
        });
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IInboxChangesFeature>(host.Services, client);

        // Act
        await feature.ReadChangesAsync("history:100:page-2", entireInbox: false, default);

        // Assert
        var history = QueryHelpers.ParseQuery(transport.Requests[0].RequestUri!.Query);
        // The SDK omits maxResults=100 because it is Gmail's default page size.
        Assert.Equal(("100", "page-2"), (history["startHistoryId"].ToString(), history["pageToken"].ToString()));
        var message = transport.Requests[1];
        Assert.Equal("/gmail/v1/users/me/messages/g1", message.RequestUri!.AbsolutePath);
        var query = QueryHelpers.ParseQuery(message.RequestUri.Query);
        Assert.Equal("metadata", query["format"].ToString());
        Assert.Equal("From,Subject", query["metadataHeaders"].ToString());
        Assert.All(transport.Requests, r => Assert.Equal(("Bearer token", HttpMethod.Get), (r.Headers.Authorization?.ToString(), r.Method)));
    }

    [Fact]
    public async Task FullGmailBackfillContinuesBeyondTheNormalSnapshotLimit()
    {
        // Arrange
        var transport = new ScriptedHttpHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/gmail/v1/users/me/messages" => Json(new { messages = new[] { new { id = "old" } }, nextPageToken = "more" }),
            "/gmail/v1/users/me/messages/old" => Json(Metadata("old", "INBOX")),
            _ => throw new InvalidOperationException("Unexpected provider request.")
        });
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IInboxChangesFeature>(host.Services, client);

        // Act
        var snapshot = await feature.ReadChangesAsync("full:100:500:page6", entireInbox: true, default);

        // Assert
        Assert.Equal(("full:100:501:more", true, true), (snapshot.NextCursor, snapshot.HasMore, snapshot.IsFullSnapshot));
        Assert.Equal("old", Assert.Single(snapshot.Upserts).Id);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{}", nameof(AccountProviderFailure.ReconnectRequired))]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":{\"errors\":[{\"reason\":\"insufficientPermissions\"}]}}", nameof(AccountProviderFailure.ReconnectRequired))]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":{\"errors\":[{\"reason\":\"rateLimitExceeded\"}]}}", nameof(AccountProviderFailure.Throttled))]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}", nameof(AccountProviderFailure.Transient))]
    [InlineData(HttpStatusCode.Found, "", nameof(AccountProviderFailure.Transient))]
    [InlineData(HttpStatusCode.OK, "[]", nameof(AccountProviderFailure.Transient))]
    [InlineData(HttpStatusCode.OK, "{\"historyId\":\"not-a-number\"}", nameof(AccountProviderFailure.Transient))]
    public async Task GmailFailuresMapToSyncFailuresWithASingleRequest(HttpStatusCode status, string body, string failure)
    {
        // Arrange
        var transport = new ScriptedHttpHandler(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var feature = GoogleTestServices.Bind<IInboxChangesFeature>(host.Services, client);

        // Act
        var error = await Assert.ThrowsAsync<AccountProviderException>(() =>
            feature.ReadChangesAsync(null, entireInbox: false, default));

        // Assert
        Assert.Equal(Enum.Parse<AccountProviderFailure>(failure), error.Failure);
        Assert.Single(transport.Requests);
    }

    private static HttpResponseMessage RespondToInboxReads(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath[("/gmail/v1/users/me/".Length)..];
        var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
        return path switch
        {
            "profile" => Json(new { historyId = "100" }),
            "messages" => Json(new { messages = new[] { new { id = "g1" }, new { id = "gone" } } }),
            "history" when query["startHistoryId"] == "100" => Json(new
            {
                historyId = "120",
                history = new object[]
                {
                    new { messagesAdded = new[] { new { message = new { id = "g2" } } } },
                    new { labelsRemoved = new[] { new { message = new { id = "g1" } } } },
                    new { messagesDeleted = new[] { new { message = new { id = "g3" } } } }
                }
            }),
            "history" => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") },
            "messages/g1" => Json(Metadata("g1", "INBOX", "UNREAD")),
            "messages/g2" => Json(Metadata("g2", "INBOX")),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
        };
    }

    private static object Metadata(string id, params string[] labels) => new
    {
        id, threadId = $"thread-{id}", labelIds = labels, snippet = "Hi &amp; bye", internalDate = "1764579600000",
        payload = new { headers = new[] { new { name = "From", value = "Ann <ann@example.test>" }, new { name = "Subject", value = "Tom & Jerry" } } }
    };

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    private sealed class HtmlToText(Func<string, string> convert) : IHtmlToText
    {
        public string Convert(string html) => convert(html);
    }
}
