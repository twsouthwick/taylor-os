using System.Net;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;
using TayOs.Testing.Fakes;

namespace TayOs.Provider.Google.Tests;

[Trait("Category", "Unit")]
public sealed class GmailMailboxCleanupWriterTests
{
    [Theory]
    [InlineData(MailSuggestion.Archive, "remove-label:INBOX", "Archive (remove Inbox label)",
        MailCleanupCacheEffect.RemoveSourceAndKeepOtherMemberships)]
    [InlineData(MailSuggestion.Delete, "TRASH", "Move to Trash", MailCleanupCacheEffect.RemoveAll)]
    public void EachPublishedDestinationDescribesItsRecoverableGmailCleanup(MailSuggestion suggestion, string id, string label,
        MailCleanupCacheEffect cacheEffect)
    {
        // Arrange
        using var host = GoogleTestServices.CreateBuilder().Build();
        var metadata = host.Services.GetRequiredKeyedService<AccountProviderMetadata>(ConnectedAccountProviders.Google).Features;

        // Act
        var cleanup = metadata.Get<MailCleanupFeature>();

        // Assert
        Assert.Equal("Gmail", metadata.Get<MailThreadSource>()?.Kind.Label);
        var destination = Assert.IsType<MailCleanupDestination>(Assert.IsType<MailCleanupFeature>(cleanup).Destination(suggestion));
        Assert.Equal((id, label, cacheEffect), (destination.Id, destination.Label, destination.CacheEffect));
    }

    [Theory]
    [InlineData(MailSuggestion.Archive,
        "https://gmail.googleapis.com/gmail/v1/users/me/messages/id%2F1/modify", "{\"removeLabelIds\":[\"INBOX\"]}")]
    [InlineData(MailSuggestion.Delete, "https://gmail.googleapis.com/gmail/v1/users/me/messages/id%2F1/trash", "")]
    public async Task EachPublishedDestinationIsASingleRecoverablePost(MailSuggestion suggestion, string url, string body)
    {
        // Arrange
        var transport = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(InInbox) });
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var metadata = host.Services.GetRequiredKeyedService<AccountProviderMetadata>(ConnectedAccountProviders.Google).Features;
        var destination = metadata.Get<MailCleanupFeature>()!.Destination(suggestion)!;
        var move = GoogleTestServices.Bind<IMailMoveFeature>(host.Services, client, "synthetic-token");

        // Act
        var result = await move.MoveAsync("id/1", destination.Id, (_, _) => Task.FromResult(true), default);

        // Assert
        Assert.Equal(CleanupWriteResult.Moved, result);
        Assert.Equal(2, transport.Requests.Count);
        var check = transport.Requests[0];
        Assert.Equal((HttpMethod.Get, "https://gmail.googleapis.com/gmail/v1/users/me/messages/id%2F1?format=minimal"), (check.Method, check.RequestUri!.AbsoluteUri));
        var sent = transport.Requests[1];
        Assert.Equal((HttpMethod.Post, url, "Bearer synthetic-token", body), (sent.Method, sent.RequestUri!.AbsoluteUri, sent.Headers.Authorization?.ToString(),
                sent.Body is null ? "" : System.Text.Encoding.UTF8.GetString(sent.Body)));
    }

    [Theory]
    [InlineData(null, GmailCleanupDestination.Trash)]
    [InlineData("Label_9", GmailCleanupDestination.Trash)]
    [InlineData("Label_9", GmailCleanupDestination.Archive)]
    public async Task GmailMailNoLongerInTheExpectedFolderNeverSendsAWrite(string? source, string destination)
    {
        // Arrange
        var transport = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"labelIds\":[\"CATEGORY_UPDATES\"]}") });

        // Act
        var result = await MoveAsync(transport, "id", destination, source);

        // Assert
        Assert.Equal(CleanupWriteResult.NotInExpectedFolder, result);
        Assert.Equal(HttpMethod.Get, Assert.Single(transport.Requests).Method);
    }

    [Fact]
    public async Task RemovingAWatchedLabelLeavesOtherLabelsAloneAfterRecheckingApproval()
    {
        // Arrange
        var transport = WatchedLabelTransport();
        HttpMethod[] requestsAtApproval = [];

        // Act
        var result = await MoveAsync(transport, "id", GmailCleanupDestination.Archive, "Label_9", _ =>
        {
            requestsAtApproval = [.. transport.Requests.Select(r => r.Method)];
            return Task.FromResult(true);
        });

        // Assert
        Assert.Equal(CleanupWriteResult.Moved, result);
        Assert.Equal([HttpMethod.Get], requestsAtApproval);
        Assert.Equal("""{"removeLabelIds":["Label_9"]}""", System.Text.Encoding.UTF8.GetString(Assert.Single(transport.Requests, r => r.Method == HttpMethod.Post).Body!));
    }

    [Fact]
    public async Task RemovingAWatchedLabelSendsNoWriteWhenApprovalIsWithdrawn()
    {
        // Arrange
        var transport = WatchedLabelTransport();
        HttpMethod[] requestsAtApproval = [];

        // Act
        var result = await MoveAsync(transport, "id", GmailCleanupDestination.Archive, "Label_9", _ =>
        {
            requestsAtApproval = [.. transport.Requests.Select(r => r.Method)];
            return Task.FromResult(false);
        });

        // Assert
        Assert.Null(result);
        Assert.Equal([HttpMethod.Get], requestsAtApproval);
        Assert.Single(transport.Requests);
    }

    private const string InInbox = "{\"labelIds\":[\"INBOX\",\"UNREAD\"]}";

    [Theory]
    [InlineData("deleteditems")]
    [InlineData("SPAM")]
    public async Task AnyOtherDestinationIsRefusedBeforeAnyRequest(string destination)
    {
        // Arrange
        var transport = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));

        // Act
        var error = await Record.ExceptionAsync(() => MoveAsync(transport, "id", destination));

        // Assert
        Assert.IsType<ArgumentOutOfRangeException>(error);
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
        // Arrange
        var transport = new ScriptedHttpHandler(request => request.Method == HttpMethod.Get
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(InInbox) }
            : new HttpResponseMessage(status) { Content = new StringContent(body) });

        // Act
        var result = await MoveAsync(transport, "id", GmailCleanupDestination.Archive);

        // Assert
        Assert.Equal(Enum.Parse<CleanupWriteResult>(expected), result);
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
        // Arrange
        var transport = new ScriptedHttpHandler(request =>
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

        // Act
        var result = await MoveAsync(transport, "id", destination);

        // Assert
        Assert.Equal(CleanupWriteResult.Unknown, result);
        Assert.Single(transport.Requests, r => r.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"labelIds\":\"INBOX\"}")]
    public async Task AnUnreadableGmailLabelCheckTrashesNothing(string body)
    {
        // Arrange
        var transport = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });

        // Act
        var result = await MoveAsync(transport, "id", GmailCleanupDestination.Trash);

        // Assert
        Assert.Equal(CleanupWriteResult.Failed, result);
        Assert.Equal(HttpMethod.Get, Assert.Single(transport.Requests).Method);
    }

    private static ScriptedHttpHandler WatchedLabelTransport() => new(request => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(request.Method == HttpMethod.Get
            ? """{"labelIds":["Label_9","Label_2"]}""" : """{"labelIds":["Label_2"]}""")
    });

    private static async Task<CleanupWriteResult?> MoveAsync(HttpMessageHandler transport, string id, string destination,
        string? source = null, Func<CancellationToken, Task<bool>>? reauthorize = null)
    {
        using var client = new HttpClient(transport);
        using var host = GoogleTestServices.CreateBuilder().Build();
        var writer = host.Services.GetRequiredKeyedService<IMailboxCleanupWriter>(ConnectedAccountProviders.Google);
        return await writer.MoveAsync(client, "synthetic-token", id, source, destination, reauthorize ?? (_ => Task.FromResult(true)), default);
    }
}
