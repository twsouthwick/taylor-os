using System.Net;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Providers.Microsoft.Tests;

[Trait("Category", "Unit")]
public sealed class GraphMailboxCleanupWriterTests
{
    // The Graph SDK names the move action's parameter as Graph's metadata does (DestinationId); Graph matches it case-insensitively.
    [Theory]
    [InlineData(MailSuggestion.Archive, "archive", "Move to Archive",
        "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/id%2F1/move", "{\"DestinationId\":\"archive\"}")]
    [InlineData(MailSuggestion.Delete, "deleteditems", "Move to Deleted Items",
        "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/id%2F1/move", "{\"DestinationId\":\"deleteditems\"}")]
    public async Task EachPublishedDestinationIsASingleRecoverablePost(MailSuggestion suggestion, string id, string label,
        string url, string body)
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(InInbox) });
        using var client = new HttpClient(transport);
        using var host = MicrosoftTestServices.CreateBuilder().Build();
        var metadata = host.Services.GetRequiredKeyedService<AccountProviderMetadata>(ConnectedAccountProviders.Graph).Features;
        Assert.Equal("Outlook", metadata.Get<MailThreadSource>()?.Kind.Label);
        var cleanup = Assert.IsType<MailCleanupFeature>(metadata.Get<MailCleanupFeature>());
        var destination = Assert.IsType<MailCleanupDestination>(cleanup.Destination(suggestion));
        Assert.Equal((id, label, MailCleanupCacheEffect.RemoveSource), (destination.Id, destination.Label, destination.CacheEffect));
        Assert.Empty(transport.Requests);

        var move = MicrosoftTestServices.Bind<IMailMoveFeature>(host.Services, client, "synthetic-token");
        Assert.Equal(CleanupWriteResult.Moved, await move.MoveAsync("id/1", destination.Id, (_, _) => Task.FromResult(true), default));

        var (method, uri, auth, content) = transport.Requests[^1];
        Assert.Equal((HttpMethod.Post, url, "Bearer synthetic-token", body), (method, uri, auth, content));
        Assert.Single(transport.Requests);
    }

    private const string InInbox = "{\"labelIds\":[\"INBOX\",\"UNREAD\"]}";

    [Theory]
    [InlineData(GmailCleanupDestination.Trash)]
    [InlineData("recoverableitemspurges")]
    public async Task AnyOtherDestinationIsRefusedBeforeAnyRequest(string destination)
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MoveAsync(transport,
            "synthetic-token", "id", destination));
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "NotInExpectedFolder")]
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

        Assert.Equal(Enum.Parse<CleanupWriteResult>(expected), await MoveAsync(transport,
            "synthetic-token", "id", OutlookCleanupDestination.Archive));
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

        Assert.Equal(CleanupWriteResult.ReconnectRequired, await MoveAsync(transport,
            "synthetic-token", "id", OutlookCleanupDestination.Archive));
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task ATransportFailureLeavesTheOutcomeUnknown()
    {
        var transport = new Transport(_ => throw new HttpRequestException("connection reset"));

        Assert.Equal(CleanupWriteResult.Unknown, await MoveAsync(transport,
            "synthetic-token", "id", OutlookCleanupDestination.Archive));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, CleanupWriteResult.Moved)]
    [InlineData(HttpStatusCode.NotFound, CleanupWriteResult.NotInExpectedFolder)]
    public async Task AWatchedFolderMoveUsesOnlyTheSpecifiedFolder(HttpStatusCode status, CleanupWriteResult result)
    {
        var transport = new Transport(_ => new HttpResponseMessage(status));

        Assert.Equal(result, await MoveAsync(transport, "synthetic-token", "id/1", OutlookCleanupDestination.Archive, "folder/id"));
        Assert.Equal("https://graph.microsoft.com/v1.0/me/mailFolders/folder%2Fid/messages/id%2F1/move",
            Assert.Single(transport.Requests).Uri);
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

    [Fact]
    public async Task MailMoveSendsThroughTheAccountClient()
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        using var client = new HttpClient(transport);
        using var host = MicrosoftTestServices.CreateBuilder().Build();
        var tokens = new MicrosoftTestServices.TestTokens("synthetic-token");

        var move = Assert.IsAssignableFrom<IMailMoveFeature>(
            MicrosoftTestServices.Features(host.Services, client, tokens).Get<IMailMoveFeature>());

        Assert.Equal(CleanupWriteResult.Moved, await move.MoveAsync("id", OutlookCleanupDestination.Archive, (_, _) => Task.FromResult(true), default));
        var (method, uri, auth, _) = Assert.Single(transport.Requests);
        Assert.Equal((HttpMethod.Post, "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/id/move", "Bearer synthetic-token"),
            (method, uri, auth));
    }

    private static async Task<CleanupWriteResult?> MoveAsync(HttpMessageHandler transport, string accessToken, string id, string destination,
        string? source = null)
    {
        using var client = new HttpClient(transport);
        using var host = MicrosoftTestServices.CreateBuilder().Build();
        var writer = host.Services.GetRequiredKeyedService<IMailboxCleanupWriter>(ConnectedAccountProviders.Graph);
        return await writer.MoveAsync(client, accessToken, id, source, destination, _ => Task.FromResult(true), default);
    }
}
