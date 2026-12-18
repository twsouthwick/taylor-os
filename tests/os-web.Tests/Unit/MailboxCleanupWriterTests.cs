using System.Net;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class MailboxCleanupWriterTests
{
    [Theory]
    [InlineData(ConnectedAccountProviders.Graph, CleanupGrouping.OutlookArchive,
        "https://graph.microsoft.com/v1.0/me/messages/id%2F1/move", "{\"destinationId\":\"archive\"}")]
    [InlineData(ConnectedAccountProviders.Graph, CleanupGrouping.OutlookDeletedItems,
        "https://graph.microsoft.com/v1.0/me/messages/id%2F1/move", "{\"destinationId\":\"deleteditems\"}")]
    [InlineData(ConnectedAccountProviders.Google, CleanupGrouping.GmailArchive,
        "https://gmail.googleapis.com/gmail/v1/users/me/messages/id%2F1/modify", "{\"removeLabelIds\":[\"INBOX\"]}")]
    [InlineData(ConnectedAccountProviders.Google, CleanupGrouping.GmailTrash,
        "https://gmail.googleapis.com/gmail/v1/users/me/messages/id%2F1/trash", "")]
    public async Task EachDestinationIsASingleRecoverablePost(string provider, string destination, string url, string body)
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK));

        Assert.Equal(CleanupWriteResult.Moved, await new MailboxCleanupWriter().MoveAsync(new HttpClient(transport), provider,
            "synthetic-token", "id/1", destination, default));

        var (method, uri, auth, content) = Assert.Single(transport.Requests);
        Assert.Equal((HttpMethod.Post, url, "Bearer synthetic-token", body), (method, uri, auth, content));
    }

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
    [InlineData(HttpStatusCode.BadRequest, "", "Failed")]
    public async Task ProviderResponsesMapToOutcomes(HttpStatusCode status, string body, string expected)
    {
        var transport = new Transport(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });

        Assert.Equal(Enum.Parse<CleanupWriteResult>(expected), await new MailboxCleanupWriter().MoveAsync(new HttpClient(transport), ConnectedAccountProviders.Google,
            "synthetic-token", "id", CleanupGrouping.GmailTrash, default));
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
