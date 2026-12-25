using System.Net;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Provider.Google.Tests;

[Trait("Category", "Unit")]
public sealed class GmailMailboxCleanupWriterTests
{
    [Theory]
    [InlineData(MailSuggestion.Archive, "remove-label:INBOX", "Archive (remove Inbox label)",
        MailCleanupCacheEffect.RemoveSourceAndKeepOtherMemberships,
        "https://gmail.googleapis.com/gmail/v1/users/me/messages/id%2F1/modify", "{\"removeLabelIds\":[\"INBOX\"]}")]
    [InlineData(MailSuggestion.Delete, "TRASH", "Move to Trash", MailCleanupCacheEffect.RemoveAll,
        "https://gmail.googleapis.com/gmail/v1/users/me/messages/id%2F1/trash", "")]
    public async Task EachPublishedDestinationIsASingleRecoverablePost(MailSuggestion suggestion, string id, string label,
        MailCleanupCacheEffect cacheEffect, string url, string body)
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(InInbox) });
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var metadata = host.Services.GetRequiredKeyedService<AccountProviderMetadata>(ConnectedAccountProviders.Google).Features;
        Assert.Equal("Gmail", metadata.Get<MailThreadSource>()?.Kind.Label);
        var cleanup = Assert.IsType<MailCleanupFeature>(metadata.Get<MailCleanupFeature>());
        var destination = Assert.IsType<MailCleanupDestination>(cleanup.Destination(suggestion));
        Assert.Equal((id, label, cacheEffect), (destination.Id, destination.Label, destination.CacheEffect));
        Assert.Empty(transport.Requests);

        var move = GoogleTestServices.Bind<IMailMoveFeature>(host.Services, client, "synthetic-token");
        Assert.Equal(CleanupWriteResult.Moved, await move.MoveAsync("id/1", destination.Id, (_, _) => Task.FromResult(true), default));

        var (method, uri, auth, content) = transport.Requests[^1];
        Assert.Equal((HttpMethod.Post, url, "Bearer synthetic-token", body), (method, uri, auth, content));
        var check = Assert.Single(transport.Requests[..^1]);
        Assert.Equal((HttpMethod.Get, "https://gmail.googleapis.com/gmail/v1/users/me/messages/id%2F1?format=minimal"), (check.Method, check.Uri));
    }

    [Theory]
    [InlineData(null, GmailCleanupDestination.Trash)]
    [InlineData("Label_9", GmailCleanupDestination.Trash)]
    [InlineData("Label_9", GmailCleanupDestination.Archive)]
    public async Task GmailMailNoLongerInTheExpectedFolderNeverSendsAWrite(string? source, string destination)
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"labelIds\":[\"CATEGORY_UPDATES\"]}") });

        Assert.Equal(CleanupWriteResult.NotInExpectedFolder, await MoveAsync(transport, "id", destination, source));
        Assert.Equal(HttpMethod.Get, Assert.Single(transport.Requests).Method);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemovingAWatchedLabelLeavesOtherLabelsAloneAndRechecksApproval(bool authorized)
    {
        var transport = new Transport(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.Method == HttpMethod.Get
                ? """{"labelIds":["Label_9","Label_2"]}""" : """{"labelIds":["Label_2"]}""")
        });

        var result = await MoveAsync(transport, "id", GmailCleanupDestination.Archive, "Label_9", _ =>
        {
            Assert.Equal(HttpMethod.Get, Assert.Single(transport.Requests).Method);
            return Task.FromResult(authorized);
        });

        Assert.Equal(authorized ? CleanupWriteResult.Moved : null, result);
        if (authorized)
        {
            Assert.Equal("""{"removeLabelIds":["Label_9"]}""", Assert.Single(transport.Requests, r => r.Method == HttpMethod.Post).Body);
        }
        else
        {
            Assert.Single(transport.Requests);
        }
    }

    private const string InInbox = "{\"labelIds\":[\"INBOX\",\"UNREAD\"]}";

    [Theory]
    [InlineData("deleteditems")]
    [InlineData("SPAM")]
    public async Task AnyOtherDestinationIsRefusedBeforeAnyRequest(string destination)
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MoveAsync(transport, "id", destination));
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
        var transport = new Transport(request => request.Method == HttpMethod.Get
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(InInbox) }
            : new HttpResponseMessage(status) { Content = new StringContent(body) });

        Assert.Equal(Enum.Parse<CleanupWriteResult>(expected), await MoveAsync(transport, "id", GmailCleanupDestination.Archive));
    }

    // A Gmail write is sent once, never by the SDK's retrying transport: a server error, a transport failure or a success the
    // SDK can't read as the changed message leaves the outcome unknown rather than retrying or reporting success.
    [Theory]
    [InlineData(GmailCleanupDestination.Archive, "503")]
    [InlineData(GmailCleanupDestination.Archive, "throw")]
    [InlineData(GmailCleanupDestination.Archive, "not json")]
    [InlineData(GmailCleanupDestination.Trash, "503")]
    [InlineData(GmailCleanupDestination.Trash, "throw")]
    [InlineData(GmailCleanupDestination.Trash, "not json")]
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

        Assert.Equal(CleanupWriteResult.Unknown, await MoveAsync(transport, "id", destination));
        Assert.Single(transport.Requests, r => r.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"labelIds\":\"INBOX\"}")]
    public async Task AnUnreadableGmailLabelCheckTrashesNothing(string body)
    {
        var transport = new Transport(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });

        Assert.Equal(CleanupWriteResult.Failed, await MoveAsync(transport, "id", GmailCleanupDestination.Trash));
        Assert.Equal(HttpMethod.Get, Assert.Single(transport.Requests).Method);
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

    private static async Task<CleanupWriteResult?> MoveAsync(HttpMessageHandler transport, string id, string destination,
        string? source = null, Func<CancellationToken, Task<bool>>? reauthorize = null)
    {
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var writer = host.Services.GetRequiredKeyedService<IMailboxCleanupWriter>(ConnectedAccountProviders.Google);
        return await writer.MoveAsync(client, "synthetic-token", id, source, destination, reauthorize ?? (_ => Task.FromResult(true)), default);
    }
}
