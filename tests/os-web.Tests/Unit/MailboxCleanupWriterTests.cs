using System.Net;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class MailboxCleanupWriterTests
{
    // The Graph SDK names the move action's parameter as Graph's metadata does (DestinationId); Graph matches it case-insensitively.
    [Theory]
    [InlineData(ConnectedAccountProviders.Graph, CleanupGrouping.OutlookArchive,
        "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/id%2F1/move", "{\"DestinationId\":\"archive\"}")]
    [InlineData(ConnectedAccountProviders.Graph, CleanupGrouping.OutlookDeletedItems,
        "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/id%2F1/move", "{\"DestinationId\":\"deleteditems\"}")]
    [InlineData(ConnectedAccountProviders.Google, CleanupGrouping.GmailArchive,
        "https://gmail.googleapis.com/gmail/v1/users/me/messages/id%2F1/modify", "{\"removeLabelIds\":[\"INBOX\"]}")]
    [InlineData(ConnectedAccountProviders.Google, CleanupGrouping.GmailTrash,
        "https://gmail.googleapis.com/gmail/v1/users/me/messages/id%2F1/trash", "")]
    public async Task EachDestinationIsASingleRecoverablePost(string provider, string destination, string url, string body)
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(InInbox) });

        Assert.Equal(CleanupWriteResult.Moved, await new MailboxCleanupWriter().MoveAsync(new HttpClient(transport), provider,
            "synthetic-token", "id/1", destination, default));

        var (method, uri, auth, content) = transport.Requests[^1];
        Assert.Equal((HttpMethod.Post, url, "Bearer synthetic-token", body), (method, uri, auth, content));
        // Only Trash reads the message's labels first; nothing else is sent.
        Assert.All(transport.Requests[..^1], r => Assert.Equal((HttpMethod.Get,
            "https://gmail.googleapis.com/gmail/v1/users/me/messages/id%2F1?format=minimal"), (r.Method, r.Uri)));
        Assert.Equal(destination == CleanupGrouping.GmailTrash ? 2 : 1, transport.Requests.Count);
    }

    [Fact]
    public async Task GmailMailNoLongerInTheInboxIsNotTrashed()
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"labelIds\":[\"CATEGORY_UPDATES\"]}") });

        Assert.Equal(CleanupWriteResult.NotInInbox, await new MailboxCleanupWriter().MoveAsync(new HttpClient(transport),
            ConnectedAccountProviders.Google, "synthetic-token", "id", CleanupGrouping.GmailTrash, default));
        Assert.Equal(HttpMethod.Get, Assert.Single(transport.Requests).Method);
    }

    private const string InInbox = "{\"labelIds\":[\"INBOX\",\"UNREAD\"]}";

    [Theory]
    [InlineData(ConnectedAccountProviders.Graph, CleanupGrouping.GmailTrash)]
    [InlineData(ConnectedAccountProviders.Google, CleanupGrouping.OutlookDeletedItems)]
    [InlineData(ConnectedAccountProviders.Graph, "recoverableitemspurges")]
    [InlineData(ConnectedAccountProviders.Google, "SPAM")]
    [InlineData("synthetic", CleanupGrouping.GmailTrash)]
    public async Task AnyOtherDestinationIsRefusedBeforeAnyRequest(string provider, string destination)
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new MailboxCleanupWriter().MoveAsync(new HttpClient(transport),
            provider, "synthetic-token", "id", destination, default));
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "", "NotFound")]
    [InlineData(HttpStatusCode.Unauthorized, "", "ReconnectRequired")]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":{\"code\":403}}", "ReconnectRequired")]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":{\"errors\":[{\"reason\":\"rateLimitExceeded\"}]}}", "Throttled")]
    [InlineData(HttpStatusCode.TooManyRequests, "", "Throttled")]
    [InlineData(HttpStatusCode.GatewayTimeout, "", "Unknown")]
    [InlineData(HttpStatusCode.InternalServerError, "", "Unknown")]
    [InlineData(HttpStatusCode.BadGateway, "", "Unknown")]
    [InlineData(HttpStatusCode.BadRequest, "", "Failed")]
    public async Task ProviderResponsesMapToOutcomes(HttpStatusCode status, string body, string expected)
    {
        var transport = new Transport(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });

        Assert.Equal(Enum.Parse<CleanupWriteResult>(expected), await new MailboxCleanupWriter().MoveAsync(new HttpClient(transport), ConnectedAccountProviders.Google,
            "synthetic-token", "id", CleanupGrouping.GmailArchive, default));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "NotFound")]
    [InlineData(HttpStatusCode.Unauthorized, "ReconnectRequired")]
    [InlineData(HttpStatusCode.Forbidden, "ReconnectRequired")]
    [InlineData(HttpStatusCode.TooManyRequests, "Throttled")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Unknown")]
    [InlineData(HttpStatusCode.BadRequest, "Failed")]
    public async Task OutlookMovesAreSentOnceAndMapToOutcomes(HttpStatusCode status, string expected)
    {
        var transport = new Transport(request =>
        {
            Assert.Equal("IdType=\"ImmutableId\"", Assert.Single(request.Headers.GetValues("Prefer")));
            var response = new HttpResponseMessage(status) { Content = new StringContent("{\"error\":{\"code\":\"synthetic\"}}") };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return response;
        });

        Assert.Equal(Enum.Parse<CleanupWriteResult>(expected), await new MailboxCleanupWriter().MoveAsync(new HttpClient(transport),
            ConnectedAccountProviders.Graph, "synthetic-token", "id", CleanupGrouping.OutlookArchive, default));
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task AClaimsChallengedOutlookMoveIsNotResent()
    {
        var transport = new Transport(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            response.Headers.WwwAuthenticate.ParseAdd(
                "Bearer realm=\"\", error=\"insufficient_claims\", claims=\"eyJhY2Nlc3NfdG9rZW4iOnt9fQ==\"");
            return response;
        });

        Assert.Equal(CleanupWriteResult.ReconnectRequired, await new MailboxCleanupWriter().MoveAsync(new HttpClient(transport),
            ConnectedAccountProviders.Graph, "synthetic-token", "id", CleanupGrouping.OutlookArchive, default));
        Assert.Single(transport.Requests);
    }

    // A Gmail write is sent once, never by the SDK's retrying transport: a server error, a transport failure or a success the
    // SDK can't read as the changed message leaves the outcome unknown rather than retrying or reporting success.
    [Theory]
    [InlineData(CleanupGrouping.GmailArchive, "503")]
    [InlineData(CleanupGrouping.GmailArchive, "throw")]
    [InlineData(CleanupGrouping.GmailArchive, "not json")]
    [InlineData(CleanupGrouping.GmailTrash, "503")]
    [InlineData(CleanupGrouping.GmailTrash, "throw")]
    [InlineData(CleanupGrouping.GmailTrash, "not json")]
    public async Task AnUnconfirmedGmailWriteIsSentOnceAndLeftUnknown(string destination, string outcome)
    {
        var transport = new Transport(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(InInbox) };
            }
            return outcome switch
            {
                "throw" => throw new HttpRequestException("connection reset"),
                "503" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Headers = { RetryAfter = new(TimeSpan.Zero) } },
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(outcome) }
            };
        });

        Assert.Equal(CleanupWriteResult.Unknown, await new MailboxCleanupWriter().MoveAsync(new HttpClient(transport),
            ConnectedAccountProviders.Google, "synthetic-token", "id", destination, default));
        Assert.Single(transport.Requests, r => r.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"labelIds\":\"INBOX\"}")]
    public async Task AnUnreadableGmailLabelCheckTrashesNothing(string body)
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });

        Assert.Equal(CleanupWriteResult.Failed, await new MailboxCleanupWriter().MoveAsync(new HttpClient(transport),
            ConnectedAccountProviders.Google, "synthetic-token", "id", CleanupGrouping.GmailTrash, default));
        Assert.Equal(HttpMethod.Get, Assert.Single(transport.Requests).Method);
    }

    [Fact]
    public async Task ATransportFailureLeavesTheOutcomeUnknown()
    {
        var transport = new Transport(_ => throw new HttpRequestException("connection reset"));

        Assert.Equal(CleanupWriteResult.Unknown, await new MailboxCleanupWriter().MoveAsync(new HttpClient(transport),
            ConnectedAccountProviders.Graph, "synthetic-token", "id", CleanupGrouping.OutlookArchive, default));
    }

    private sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Uri, string? Auth, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return respond(request);
        }
    }
}
