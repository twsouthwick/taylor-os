using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using TayOs.Services;
using Xunit;

namespace TayOs.Google.Tests;

[Trait("Category", "Unit")]
public sealed class GmailReaderTests
{
    [Fact]
    public async Task GmailConversationReadsAllFoldersAndOnlyFetchesExtraPartsThatAreBodyText()
    {
        const string end = "Reply to the archived discussion!";
        var transport = new Transport(request => request.RequestUri!.AbsolutePath switch
        {
            "/gmail/v1/users/me/threads/one" => Json(new
            {
                id = "one",
                messages = new[]
                {
                    new { id = "inbox", threadId = "one", internalDate = "2000", labelIds = new[] { "INBOX" }, payload = Plain("Inbox note") },
                    new { id = "sent", threadId = "one", internalDate = "1000", labelIds = new[] { "SENT" }, payload = (object)new
                    {
                        mimeType = "multipart/mixed", parts = new object[]
                        {
                            new { mimeType = "text/plain", body = new { size = end.Length, attachmentId = "inline-body" } },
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
        var thread = new TriageThread("t:one", "one", [new("inbox", 0, null)]);
        var result = await new GmailConversationFeature(Binding(client), _ => throw new InvalidOperationException("Unexpected HTML body."))
            .ReadAsync(thread, _ => Task.CompletedTask, default);

        Assert.Equal(["sent", "inbox"], result.Select(m => m.Id));
        Assert.Equal(end, result[0].Body.Trim());
        Assert.Equal("Inbox note", result[1].Body);
        var query = QueryHelpers.ParseQuery(transport.Requests[0].RequestUri!.Query);
        Assert.True(!query.TryGetValue("format", out var format) || format == "full"); // Gmail's default is full.
        Assert.Equal(2, transport.Requests.Count);
        Assert.All(transport.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));

        static object Plain(string value) => new { mimeType = "text/plain", body = Data(value) };
        static object Data(string value) => new { data = WebEncoders.Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes(value)), size = value.Length };
    }

    [Fact]
    public async Task GmailReaderTakesASnapshotThenReadsHistoryWithReadOnlyRequests()
    {
        var transport = new Transport(request =>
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
        });
        using var client = new HttpClient(transport);

        var snapshot = await GmailInboxReader.ReadAsync(client, new InboxReadRequest("token", null), default);
        var message = Assert.Single(snapshot.Upserts);
        Assert.Equal(("g1", "Ann <ann@example.test>", "Tom & Jerry", false, "Hi & bye", "thread-g1"),
            (message.Id, message.Sender, message.Subject, message.IsRead, message.Preview, message.ConversationId));
        Assert.Equal(("100", false, true), (snapshot.NextCursor, snapshot.HasMore, snapshot.IsFullSnapshot));

        // History reads see g1 leave the Inbox.
        var archived = new Transport(request => request.RequestUri!.AbsolutePath.EndsWith("/messages/g1", StringComparison.Ordinal)
            ? Json(Metadata("g1", "ARCHIVE")) : transport.Respond(request));
        using var historyClient = new HttpClient(archived);
        var history = await GmailInboxReader.ReadAsync(historyClient, new InboxReadRequest("token", "100"), default);
        Assert.Equal(["g2"], history.Upserts.Select(m => m.Id));
        Assert.Equal(["g1", "g3"], history.Removed.Order());
        Assert.Equal(("120", false, false), (history.NextCursor, history.HasMore, history.IsFullSnapshot));

        var expired = await Assert.ThrowsAsync<AccountProviderException>(() =>
            GmailInboxReader.ReadAsync(historyClient, new InboxReadRequest("token", "5"), default));
        Assert.Equal(AccountProviderFailure.CursorExpired, expired.Failure);
        Assert.All(transport.Requests.Concat(archived.Requests), r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task GmailMessageReadsSelectOnlyMetadataHeaders()
    {
        var transport = new Transport(request => request.RequestUri!.AbsolutePath switch
        {
            "/gmail/v1/users/me/history" => Json(new { historyId = "101", history = new[] { new { messagesAdded = new[] { new { message = new { id = "g1" } } } } } }),
            _ => Json(Metadata("g1", "INBOX"))
        });
        using var client = new HttpClient(transport);

        await GmailInboxReader.ReadAsync(client, new InboxReadRequest("token", "history:100:page-2"), default);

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
        var transport = new Transport(request => request.RequestUri!.AbsolutePath switch
        {
            "/gmail/v1/users/me/messages" => Json(new { messages = new[] { new { id = "old" } }, nextPageToken = "more" }),
            "/gmail/v1/users/me/messages/old" => Json(Metadata("old", "INBOX")),
            _ => throw new InvalidOperationException("Unexpected provider request.")
        });
        using var client = new HttpClient(transport);
        var snapshot = await GmailInboxReader.ReadAsync(client,
            new InboxReadRequest("token", "full:100:500:page6", EntireInbox: true), default);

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
        var transport = new Transport(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });
        using var client = new HttpClient(transport);

        var error = await Assert.ThrowsAsync<AccountProviderException>(() =>
            GmailInboxReader.ReadAsync(client, new InboxReadRequest("token", null), default));

        Assert.Equal(Enum.Parse<AccountProviderFailure>(failure), error.Failure);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task TheGoogleSdkTransportNeverSends()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => GoogleSdkSession.Gmail.Users.GetProfile("me").ExecuteAsync());
    }

    private static object Metadata(string id, params string[] labels) => new
    {
        id, threadId = $"thread-{id}", labelIds = labels, snippet = "Hi &amp; bye", internalDate = "1764579600000",
        payload = new { headers = new[] { new { name = "From", value = "Ann <ann@example.test>" }, new { name = "Subject", value = "Tom & Jerry" } } }
    };

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json") };

    private sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = respond;
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(Respond(request));
        }
    }

    private static AccountBinding Binding(HttpClient client) => new(
        new("alias", ConnectedAccountProviders.Google, "subject", Guid.Empty,
            new("token", "refresh", DateTimeOffset.UnixEpoch, "client"), []),
        new Tokens(), client, _ => true, new EmptyServices(), isCurrentClient: true);

    private sealed class EmptyServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class Tokens : IAccessTokenSource
    {
        public bool CanRetryRejected => false;
        public Task<string> GetAsync(CancellationToken ct) => Task.FromResult("token");
        public Task<string> RefreshAsync(CancellationToken ct) => throw new InvalidOperationException("Unexpected refresh.");
    }
}
