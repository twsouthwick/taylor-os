using System.Net;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Provider.Microsoft.Tests;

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
        var transport = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(InInbox) });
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

        var sent = transport.Requests[^1];
        Assert.Equal((HttpMethod.Post, url, "Bearer synthetic-token", body), (sent.Method, sent.RequestUri!.AbsoluteUri, sent.Headers.Authorization?.ToString(),
                sent.Body is null ? "" : System.Text.Encoding.UTF8.GetString(sent.Body)));
        Assert.Single(transport.Requests);
    }

    private const string InInbox = "{\"labelIds\":[\"INBOX\",\"UNREAD\"]}";

    [Theory]
    [InlineData(GmailCleanupDestination.Trash)]
    [InlineData("recoverableitemspurges")]
    public async Task AnyOtherDestinationIsRefusedBeforeAnyRequest(string destination)
    {
        var transport = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));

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
        var transport = new ScriptedHttpHandler(request =>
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
        var transport = new ScriptedHttpHandler(_ =>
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
        var transport = new ScriptedHttpHandler(_ => throw new HttpRequestException("connection reset"));

        Assert.Equal(CleanupWriteResult.Unknown, await MoveAsync(transport,
            "synthetic-token", "id", OutlookCleanupDestination.Archive));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, CleanupWriteResult.Moved)]
    [InlineData(HttpStatusCode.NotFound, CleanupWriteResult.NotInExpectedFolder)]
    public async Task AWatchedFolderMoveUsesOnlyTheSpecifiedFolder(HttpStatusCode status, CleanupWriteResult result)
    {
        var transport = new ScriptedHttpHandler(_ => new HttpResponseMessage(status));

        Assert.Equal(result, await MoveAsync(transport, "synthetic-token", "id/1", OutlookCleanupDestination.Archive, "folder/id"));
        Assert.Equal("https://graph.microsoft.com/v1.0/me/mailFolders/folder%2Fid/messages/id%2F1/move",
            Assert.Single(transport.Requests).RequestUri!.AbsoluteUri);
    }


    [Fact]
    public async Task MailMoveSendsThroughTheAccountClient()
    {
        var transport = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        using var client = new HttpClient(transport);
        using var host = MicrosoftTestServices.CreateBuilder().Build();
        var tokens = new MicrosoftTestServices.TestTokens("synthetic-token");

        var move = Assert.IsAssignableFrom<IMailMoveFeature>(
            MicrosoftTestServices.Features(host.Services, client, tokens).Get<IMailMoveFeature>());

        Assert.Equal(CleanupWriteResult.Moved, await move.MoveAsync("id", OutlookCleanupDestination.Archive, (_, _) => Task.FromResult(true), default));
        var sent = Assert.Single(transport.Requests);
        Assert.Equal((HttpMethod.Post, "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/id/move", "Bearer synthetic-token"),
            (sent.Method, sent.RequestUri!.AbsoluteUri, sent.Headers.Authorization?.ToString()));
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
