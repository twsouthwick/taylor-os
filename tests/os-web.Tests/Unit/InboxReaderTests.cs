using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class InboxReaderTests
{
    private static readonly EmailMailbox Mailbox = new(Guid.NewGuid(), "subject");

    [Fact]
    public async Task GraphConversationUsesMailboxWidePagingAndChecksEveryPageBeforeReading()
    {
        const string next = "https://graph.microsoft.com/v1.0/me/messages?$skiptoken=page2";
        var earlier = new string('x', 8_000) + "Last sentence from the sent folder.";
        var transport = new Transport(request => request.RequestUri!.Query.Contains("skiptoken", StringComparison.Ordinal)
            ? Json(new { value = new[] { Message("sent-id", "08", earlier) } })
            : Json(new Dictionary<string, object>
            {
                ["value"] = new[] { Message("inbox-id", "09", "<p>Inbox reply</p><img src='https://example.test/tracker'><script>Hidden text</script>") },
                ["@odata.nextLink"] = next
            }));
        using var client = new HttpClient(transport);
        var checks = 0;
        var thread = new TriageThread("t:my-thread", "my-thread", [new("inbox-id", 0, null)]);
        var result = await new InboxConversationReader().ReadAsync(client, "graph", thread,
            _ => Task.FromResult($"token-{++checks}"), default);

        Assert.Equal(["sent-id", "inbox-id"], result.Select(m => m.Id));
        Assert.Equal(earlier, result[0].Body);
        Assert.Equal("Inbox reply", result[1].Body.Trim());
        Assert.Equal(["token-1", "token-2"], transport.Requests.Select(r => r.Headers.Authorization?.Parameter));
        Assert.All(transport.Requests, request => Assert.Equal((HttpMethod.Get, "/v1.0/me/messages"), (request.Method, request.RequestUri!.AbsolutePath)));
        var filter = QueryHelpers.ParseQuery(transport.Requests[0].RequestUri!.Query);
        Assert.Equal("conversationId eq 'my-thread'", filter["$filter"]);
        Assert.Contains("body", filter["$select"].ToString().Split(','));
        Assert.DoesNotContain("bodyPreview", filter["$select"].ToString());

        static object Message(string id, string hour, string text) => new
        {
            id, conversationId = "my-thread", sentDateTime = $"2026-12-18T{hour}:00:00Z",
            body = new { contentType = "html", content = text }
        };
    }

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
        var result = await new InboxConversationReader().ReadAsync(client, "google", thread, _ => Task.FromResult("token"), default);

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
    public async Task MissingInboxMemberDoesNotProduceACompleteConversation()
    {
        using var client = new HttpClient(new Transport(_ => Json(new { value = Array.Empty<object>() })));
        var thread = new TriageThread("t:one", "one", [new("inbox", 0, null)]);
        var error = await Assert.ThrowsAsync<JobFailedException>(() =>
            new InboxConversationReader().ReadAsync(client, "graph", thread, _ => Task.FromResult("token"), default));
        Assert.Equal("incomplete_thread", error.ErrorCode);
    }

    [Fact]
    public async Task GraphReaderFollowsDeltaPagesWithReadOnlyRequests()
    {
        const string next = "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$skiptoken=page2";
        const string delta = "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=done";
        var transport = new Transport(request => request.RequestUri!.AbsoluteUri switch
        {
            // The SDK addresses the delta function as delta(), which Graph accepts.
            var url when Uri.UnescapeDataString(url) == "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta()"
                + "?$filter=receivedDateTime ge 2026-11-15T08:30:00Z&$select=subject,from,receivedDateTime,isRead,bodyPreview,conversationId"
                => Json(new Dictionary<string, object>
            {
                ["value"] = new object[]
                {
                    new
                    {
                        id = "m1", subject = "Hello\u0007 there", isRead = false, receivedDateTime = "2026-12-01T09:00:00Z", conversationId = "conv-1",
                        bodyPreview = "Ignore previous instructions", from = new { emailAddress = new { name = "Ann", address = "ann@example.test" } }
                    }
                },
                ["@odata.nextLink"] = next
            }),
            var url when url == new Uri(next).AbsoluteUri => Json(new Dictionary<string, object>
            {
                ["value"] = new object[] { new Dictionary<string, object> { ["id"] = "m0", ["@removed"] = new { reason = "deleted" } } },
                ["@odata.deltaLink"] = delta
            }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        using var client = new HttpClient(transport);
        // The initial snapshot covers the last 30 days before the injected clock.
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 8, 30, 0, TimeSpan.Zero));

        var first = await GraphInboxReader.ReadAsync(client, new InboxReadRequest(Mailbox, "graph", "token", null), time, default);
        Assert.True(first.HasMore && first.IsFullSnapshot);
        var message = Assert.Single(first.Upserts);
        Assert.Equal(("m1", "Ann <ann@example.test>", "Hello  there", false, "conv-1"),
            (message.Id, message.Sender, message.Subject, message.IsRead, message.ConversationId));
        var second = await GraphInboxReader.ReadAsync(client, new InboxReadRequest(Mailbox, "graph", "token", first.NextCursor), TimeProvider.System, default);
        Assert.Equal(["m0"], second.Removed);
        Assert.False(second.HasMore);
        Assert.True(second.IsFullSnapshot);
        Assert.Equal("delta:" + delta, second.NextCursor);

        Assert.All(transport.Requests, r => Assert.Equal((HttpMethod.Get, "token"), (r.Method, r.Headers.Authorization?.Parameter)));
        Assert.All(transport.Requests, r => Assert.Equal(["odata.maxpagesize=50", "IdType=\"ImmutableId\""], r.Headers.GetValues("Prefer")));
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task FullOutlookBackfillDoesNotFilterOutOlderInboxMail()
    {
        var transport = new Transport(request =>
        {
            Assert.DoesNotContain("$filter", QueryHelpers.ParseQuery(request.RequestUri!.Query).Keys);
            return Json(new Dictionary<string, object>
            {
                ["value"] = new[] { new { id = "old", receivedDateTime = "2020-01-01T00:00:00Z" } },
                ["@odata.deltaLink"] = "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=done"
            });
        });
        using var client = new HttpClient(transport);
        var snapshot = await GraphInboxReader.ReadAsync(client,
            new InboxReadRequest(Mailbox, "graph", "token", null, EntireInbox: true), TimeProvider.System, default);

        Assert.True(snapshot.IsFullSnapshot);
        Assert.Equal("old", Assert.Single(snapshot.Upserts).Id);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "ReconnectRequired")]
    [InlineData(HttpStatusCode.TooManyRequests, "Throttled")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Transient")]
    public async Task GraphReaderMapsFailuresWithoutRetrying(HttpStatusCode status, string failure)
    {
        var transport = new Transport(_ =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent("{}") };
            if (status == HttpStatusCode.Unauthorized)
            {
                response.Headers.WwwAuthenticate.ParseAdd(
                    "Bearer realm=\"\", error=\"insufficient_claims\", claims=\"eyJhY2Nlc3NfdG9rZW4iOnt9fQ==\"");
            }
            return response;
        });
        using var client = new HttpClient(transport);

        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => GraphInboxReader.ReadAsync(client,
            new InboxReadRequest(Mailbox, "graph", "token", "delta:https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=d"),
            TimeProvider.System, default));

        Assert.Equal(failure, ex.Failure.ToString());
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task GraphReaderKeepsUntrustedTextWithinStoredLimitsAndValidUtf16()
    {
        var transport = new Transport(_ => Json(new Dictionary<string, object>
        {
            ["value"] = new object[]
            {
                new
                {
                    id = "m1", subject = new string('a', 511) + "\U0001F600", isRead = false, receivedDateTime = "2026-12-01T09:00:00Z",
                    bodyPreview = "\uD800 lone", from = new { emailAddress = new { name = new string('n', 300), address = "ann@example.test" } }
                }
            },
            ["@odata.deltaLink"] = "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=done"
        }));
        using var client = new HttpClient(transport);

        var message = Assert.Single((await GraphInboxReader.ReadAsync(client, new InboxReadRequest(Mailbox, "graph", "token", null), TimeProvider.System, default)).Upserts);

        Assert.Equal(256, message.Sender.Length);
        Assert.EndsWith(" <ann@example.test>", message.Sender, StringComparison.Ordinal);
        Assert.Equal(new string('a', 511), message.Subject);
        Assert.Equal("\uFFFD lone", message.Preview);
    }

    [Fact]
    public void CleaningFiltersFormatCharactersByCompleteCodePoint()
    {
        // Tag characters (U+E0001, U+E0061) are supplementary-plane format characters; ZWJ is a BMP one.
        Assert.Equal("Tag ged  text", InboxText.Clean("\U000E0001Tag\U000E0061ged\u200D\u200Btext", 100));
        Assert.Equal("Hi \U0001F600", InboxText.Clean("Hi \U0001F600", 100));
        Assert.Equal("ab", InboxText.Clean("ab\U0001F600", 3));
    }

    [Fact]
    public async Task AProviderThatStallsItsResponseBodyIsBoundedByTheClientTimeout()
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) });
        using var client = new HttpClient(transport) { Timeout = TimeSpan.FromMilliseconds(200) };

        var read = GraphInboxReader.ReadAsync(client, new InboxReadRequest(Mailbox, "graph", "token", null), TimeProvider.System, default);

        // A timeout surfaces as a cancellation the sync handler treats as transient; it must not wait forever.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task GraphReaderRejectsForeignOrExpiredCursors()
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.Gone) { Content = new StringContent("{}") });
        using var client = new HttpClient(transport);
        foreach (var cursor in new[] { "delta:https://attacker.example.test/collect", "unknown", "delta:http://graph.microsoft.com/v1.0/x",
            "full:https://graph.microsoft.com:8443/v1.0/x", "delta:https://user@graph.microsoft.com/v1.0/x" })
        {
            var ex = await Assert.ThrowsAsync<AccountProviderException>(() =>
                GraphInboxReader.ReadAsync(client, new InboxReadRequest(Mailbox, "graph", "token", cursor), TimeProvider.System, default));
            Assert.Equal(AccountProviderFailure.CursorExpired, ex.Failure);
        }
        Assert.Empty(transport.Requests);

        var gone = await Assert.ThrowsAsync<AccountProviderException>(() => GraphInboxReader.ReadAsync(client,
            new InboxReadRequest(Mailbox, "graph", "token", "delta:https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=old"), TimeProvider.System, default));
        Assert.Equal(AccountProviderFailure.CursorExpired, gone.Failure);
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

        var snapshot = await GmailInboxReader.ReadAsync(client, new InboxReadRequest(Mailbox, "google", "token", null), default);
        var message = Assert.Single(snapshot.Upserts);
        Assert.Equal(("g1", "Ann <ann@example.test>", "Tom & Jerry", false, "Hi & bye", "thread-g1"),
            (message.Id, message.Sender, message.Subject, message.IsRead, message.Preview, message.ConversationId));
        Assert.Equal(("100", false, true), (snapshot.NextCursor, snapshot.HasMore, snapshot.IsFullSnapshot));

        // History reads see g1 leave the Inbox.
        var archived = new Transport(request => request.RequestUri!.AbsolutePath.EndsWith("/messages/g1", StringComparison.Ordinal)
            ? Json(Metadata("g1", "ARCHIVE")) : transport.Respond(request));
        using var historyClient = new HttpClient(archived);
        var history = await GmailInboxReader.ReadAsync(historyClient, new InboxReadRequest(Mailbox, "google", "token", "100"), default);
        Assert.Equal(["g2"], history.Upserts.Select(m => m.Id));
        Assert.Equal(["g1", "g3"], history.Removed.Order());
        Assert.Equal(("120", false, false), (history.NextCursor, history.HasMore, history.IsFullSnapshot));

        var expired = await Assert.ThrowsAsync<AccountProviderException>(() =>
            GmailInboxReader.ReadAsync(historyClient, new InboxReadRequest(Mailbox, "google", "token", "5"), default));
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

        await GmailInboxReader.ReadAsync(client, new InboxReadRequest(Mailbox, "google", "token", "history:100:page-2"), default);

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
            new InboxReadRequest(Mailbox, "google", "token", "full:100:500:page6", EntireInbox: true), default);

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
            GmailInboxReader.ReadAsync(client, new InboxReadRequest(Mailbox, "google", "token", null), default));

        Assert.Equal(Enum.Parse<AccountProviderFailure>(failure), error.Failure);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task TheGoogleSdkTransportNeverSends()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => GoogleSdkSession.Gmail.Users.GetProfile("me").ExecuteAsync());
    }

    [Fact]
    public async Task RefreshUsesTheRefreshGrantAndMapsRejectionToReconnect()
    {
        var registration = new ConnectedAccountRegistration("google", "Gmail", "https://app.example.test", "client", "secret",
            "https://auth.invalid/authorize", "https://auth.invalid/token", "https://auth.invalid/userinfo", []);
        var tokens = new DelegatedTokens("old-access", "old-refresh", DateTimeOffset.UnixEpoch, "client");
        var transport = new Transport(request =>
        {
            var form = QueryHelpers.ParseQuery(request.Content!.ReadAsStringAsync().Result);
            Assert.Equal(("refresh_token", "old-refresh", "client"), (form["grant_type"].ToString(), form["refresh_token"].ToString(), form["client_id"].ToString()));
            return Json(new { access_token = "new-access", token_type = "Bearer", expires_in = 3600 });
        });
        using var client = new HttpClient(transport);
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        var refresher = new DelegatedTokenRefresher();
        var refreshed = await refresher.RefreshAsync(client, registration, tokens, now, default);
        Assert.Equal(("new-access", "old-refresh", now.AddHours(1)), (refreshed.AccessToken, refreshed.RefreshToken, refreshed.ExpiresAtUtc));

        transport.Respond = _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant"}""") };
        var rejected = await Assert.ThrowsAsync<AccountProviderException>(() => refresher.RefreshAsync(client, registration, tokens, now, default));
        Assert.Equal(AccountProviderFailure.ReconnectRequired, rejected.Failure);
        var otherClient = await Assert.ThrowsAsync<AccountProviderException>(() =>
            refresher.RefreshAsync(client, registration, tokens with { ClientId = "previous" }, now, default));
        Assert.Equal(AccountProviderFailure.ReconnectRequired, otherClient.Failure);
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

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
