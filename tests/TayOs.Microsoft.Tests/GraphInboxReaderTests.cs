using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using TayOs.Services;
using Xunit;

namespace TayOs.Providers.Microsoft.Tests;

[Trait("Category", "Unit")]
public sealed class GraphInboxReaderTests
{
    [Fact]
    public async Task GraphConversationUsesMailboxWidePagingAndChecksEveryPageBeforeReading()
    {
        const string next = "https://graph.microsoft.com/v1.0/me/messages?$skiptoken=page2";
        var earlier = new string('x', 8_000) + "Last sentence from the sent folder.";
        const string inboxHtml = "<p>Inbox reply</p>";
        var transport = new Transport(request => request.RequestUri!.Query.Contains("skiptoken", StringComparison.Ordinal)
            ? Json(new { value = new[] { Message("sent-id", "08", "text", earlier) } })
            : Json(new Dictionary<string, object>
            {
                ["value"] = new[] { Message("inbox-id", "09", "html", inboxHtml) },
                ["@odata.nextLink"] = next
            }));
        using var client = new HttpClient(transport);
        var checks = 0;
        var thread = new TriageThread("t:my-thread", "my-thread", [new("inbox-id", 0, null)]);
        using var host = ConversationHost(html =>
        {
            Assert.Equal(inboxHtml, html);
            return "Inbox reply";
        });
        var tokens = 0;
        var feature = MicrosoftTestServices.Bind<IConversationFeature>(host.Services, client,
            new MicrosoftTestServices.TestTokens(() => $"token-{++tokens}"));
        var result = await feature.ReadAsync(thread, _ =>
        {
            checks++;
            return Task.CompletedTask;
        }, default);

        Assert.Equal(["sent-id", "inbox-id"], result.Select(m => m.Id));
        Assert.Equal(earlier, result[0].Body);
        Assert.Equal("Inbox reply", result[1].Body);
        Assert.Equal(4, checks);
        Assert.Equal(["token-1", "token-2"], transport.Requests.Select(r => r.Headers.Authorization?.Parameter));
        Assert.All(transport.Requests, request => Assert.Equal((HttpMethod.Get, "/v1.0/me/messages"), (request.Method, request.RequestUri!.AbsolutePath)));
        var filter = QueryHelpers.ParseQuery(transport.Requests[0].RequestUri!.Query);
        Assert.Equal("conversationId eq 'my-thread'", filter["$filter"]);
        Assert.Contains("body", filter["$select"].ToString().Split(','));
        Assert.DoesNotContain("bodyPreview", filter["$select"].ToString());

        static object Message(string id, string hour, string contentType, string text) => new
        {
            id, conversationId = "my-thread", sentDateTime = $"2026-12-18T{hour}:00:00Z",
            body = new { contentType, content = text }
        };
    }

    [Fact]
    public async Task MessageBodyReadsOnlyTheNamedMessageEvenWhenItHasAConversation()
    {
        var transport = new Transport(_ => Json(new
        {
            id = "inbox-id", conversationId = "my-thread", sentDateTime = "2026-12-18T09:00:00Z",
            from = new { emailAddress = new { address = "sam@example.com" } }, subject = "Proofs",
            body = new { contentType = "html", content = "<p>Full text</p>" }
        }));
        using var client = new HttpClient(transport);
        using var host = ConversationHost(_ => "Full text");
        var feature = MicrosoftTestServices.Bind<IMessageBodyFeature>(host.Services, client);
        var checks = 0;

        var message = await feature.ReadBodyAsync("inbox-id", _ =>
        {
            checks++;
            return Task.CompletedTask;
        }, default);

        Assert.Equal(("inbox-id", "sam@example.com", "Proofs", "Full text"), (message.Id, message.From, message.Subject, message.Body));
        Assert.Equal(2, checks);
        var request = Assert.Single(transport.Requests);
        Assert.Equal((HttpMethod.Get, "/v1.0/me/messages/inbox-id"), (request.Method, request.RequestUri!.AbsolutePath));
    }

    [Fact]
    public async Task MissingInboxMemberDoesNotProduceACompleteConversation()
    {
        using var client = new HttpClient(new Transport(_ => Json(new { value = Array.Empty<object>() })));
        var thread = new TriageThread("t:one", "one", [new("inbox", 0, null)]);
        using var host = ConversationHost(_ => throw new InvalidOperationException("Unexpected HTML body."));
        var feature = MicrosoftTestServices.Bind<IConversationFeature>(host.Services, client);
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => feature.ReadAsync(thread, _ => Task.CompletedTask, default));
        Assert.Equal(AccountProviderFailure.Incomplete, error.Failure);
    }

    [Fact]
    public async Task UnreadableConversationPayloadRemainsARetryableProviderFailure()
    {
        using var client = new HttpClient(new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{", System.Text.Encoding.UTF8, "application/json")
        }));
        using var host = ConversationHost(_ => throw new InvalidOperationException("Unexpected HTML body."));
        var feature = MicrosoftTestServices.Bind<IConversationFeature>(host.Services, client);
        var thread = new TriageThread("t:one", "one", [new("inbox", 0, null)]);

        var error = await Assert.ThrowsAsync<AccountProviderException>(() =>
            feature.ReadAsync(thread, _ => Task.CompletedTask, default));

        Assert.Equal(AccountProviderFailure.Transient, error.Failure);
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

        var first = await ReadAsync(client, null, time: time);
        Assert.True(first.HasMore && first.IsFullSnapshot);
        var message = Assert.Single(first.Upserts);
        Assert.Equal(("m1", "Ann <ann@example.test>", "Hello  there", false, "conv-1"),
            (message.Id, message.Sender, message.Subject, message.IsRead, message.ConversationId));
        var second = await ReadAsync(client, first.NextCursor);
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
        var snapshot = await ReadAsync(client, null, entireInbox: true);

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

        var ex = await Assert.ThrowsAsync<AccountProviderException>(() => ReadAsync(client,
            "delta:https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=d"));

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

        var message = Assert.Single((await ReadAsync(client, null)).Upserts);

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

        var read = ReadAsync(client, null);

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
                ReadAsync(client, cursor));
            Assert.Equal(AccountProviderFailure.CursorExpired, ex.Failure);
        }
        Assert.Empty(transport.Requests);

        var gone = await Assert.ThrowsAsync<AccountProviderException>(() => ReadAsync(client,
            "delta:https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=old"));
        Assert.Equal(AccountProviderFailure.CursorExpired, gone.Failure);
    }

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

    private static IHost ConversationHost(Func<string, string> htmlToText)
    {
        var builder = MicrosoftTestServices.CreateBuilder();
        builder.Services.AddSingleton<IHtmlToText>(new MicrosoftTestServices.HtmlToText(htmlToText));
        return builder.Build();
    }

    /// <summary>Reads Inbox changes through the account's bound feature, with the host's clock when one is given.</summary>
    private static async Task<InboxChanges> ReadAsync(HttpClient client, string? cursor, bool entireInbox = false,
        TimeProvider? time = null)
    {
        var builder = MicrosoftTestServices.CreateBuilder();
        if (time is not null)
        {
            builder.Services.AddSingleton(time);
        }
        using var host = builder.Build();
        var feature = MicrosoftTestServices.Bind<IInboxChangesFeature>(host.Services, client);
        return await feature.ReadChangesAsync(cursor, entireInbox, default);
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
