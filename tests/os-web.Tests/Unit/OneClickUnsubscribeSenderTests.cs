using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class OneClickUnsubscribeSenderTests
{
    private const string Url = "https://lists.example.test/u/synthetic?ref=encoded%2Bvalue";

    [Theory]
    [InlineData(HttpStatusCode.NoContent, CleanupUnsubscribeOutcome.Succeeded)]
    [InlineData(HttpStatusCode.Redirect, CleanupUnsubscribeOutcome.Failed)]
    [InlineData(HttpStatusCode.NotFound, CleanupUnsubscribeOutcome.Failed)]
    [InlineData(HttpStatusCode.RequestTimeout, CleanupUnsubscribeOutcome.Attempting)]
    [InlineData(HttpStatusCode.ServiceUnavailable, CleanupUnsubscribeOutcome.Attempting)]
    public async Task SendsExactlyOneCredentialFreeFormPostWithoutReadingTheResponse(HttpStatusCode status, CleanupUnsubscribeOutcome outcome)
    {
        // Arrange
        var requests = new List<(HttpMethod Method, string Uri, int Headers, string? ContentType, string? Body)>();
        var sender = Sender(async (request, ct) =>
        {
            requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Count(),
                request.Content?.Headers.ContentType?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(status)
            {
                Headers = { Location = new Uri("https://elsewhere.example.test/") },
                Content = new UnreadableContent()
            };
        });

        // Act
        var result = await sender.SendAsync(new Uri(Url), default);

        // Assert
        Assert.Equal(outcome, result);
        var request = Assert.Single(requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(Url, request.Uri);
        Assert.Equal(0, request.Headers);
        Assert.NotNull(request.Body);
        Assert.Equal("application/x-www-form-urlencoded", request.ContentType);
        Assert.Equal("List-Unsubscribe=One-Click", request.Body);
    }

    [Theory]
    [InlineData("http://lists.example.test/u")]
    [InlineData("https://lists.example.test:8443/u")]
    [InlineData("https://127.0.0.1/u")]
    public async Task NonPublicOrNonDefaultHttpsEndpointsAreBlockedWithoutARequest(string endpoint)
    {
        // Arrange
        var calls = 0;
        var sender = Sender((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });

        // Act
        var result = await sender.SendAsync(new Uri(endpoint), default);

        // Assert
        Assert.Equal(CleanupUnsubscribeOutcome.Blocked, result);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("blocked", CleanupUnsubscribeOutcome.Blocked)]
    [InlineData("reset", CleanupUnsubscribeOutcome.Attempting)]
    [InlineData("timeout", CleanupUnsubscribeOutcome.Attempting)]
    public async Task ABlockedConnectionIsReportedAndATransportFailureIsUnknown(string kind, CleanupUnsubscribeOutcome outcome)
    {
        // Arrange
        var calls = 0;
        Exception failure = kind switch
        {
            "blocked" => new HttpRequestException("Synthetic rejection", new DestinationBlockedException("Not public")),
            "reset" => new HttpRequestException("Synthetic reset"),
            _ => new TaskCanceledException("Synthetic timeout"),
        };
        var sender = Sender((_, _) =>
        {
            calls++;
            throw failure;
        });

        // Act
        var result = await sender.SendAsync(new Uri(Url), default);

        // Assert
        Assert.Equal(outcome, result);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ACallerCancellationIsRethrown()
    {
        // Arrange
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var sender = Sender((_, _) => throw new OperationCanceledException(cancelled.Token));

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.SendAsync(new Uri(Url), cancelled.Token));
    }

    [Fact]
    public void TheClientDialsThroughThePublicDestinationPolicyWithoutRedirectsCookiesOrProxy()
    {
        // Arrange
        using var services = Services(null);
        var options = services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<HttpClientFactoryOptions>>()
            .Get(IOneClickUnsubscribeSender.HttpClientName);
        var builder = new TestHandlerBuilder(services);

        // Act
        foreach (var action in options.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        // Assert
        var handler = Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.ActivityHeadersPropagator);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public void TheClientTimesOutAfterTenSeconds()
    {
        // Arrange
        using var services = Services(null);
        var factory = services.GetRequiredService<IHttpClientFactory>();

        // Act
        using var client = factory.CreateClient(IOneClickUnsubscribeSender.HttpClientName);

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(10), client.Timeout);
    }

    private static IOneClickUnsubscribeSender Sender(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        Services(new Transport(send)).GetRequiredService<IOneClickUnsubscribeSender>();

    private static ServiceProvider Services(HttpMessageHandler? transport)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging();
        builder.TayOs.AddMail();
        if (transport is not null)
        {
            builder.Services.PostConfigure<HttpClientFactoryOptions>(IOneClickUnsubscribeSender.HttpClientName,
                options => options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = transport));
        }
        return builder.Services.BuildServiceProvider();
    }

    private sealed class TestHandlerBuilder(IServiceProvider services) : HttpMessageHandlerBuilder
    {
        public override string? Name { get; set; } = IOneClickUnsubscribeSender.HttpClientName;
        public override HttpMessageHandler PrimaryHandler { get; set; } = new HttpClientHandler();
        public override IList<DelegatingHandler> AdditionalHandlers { get; } = [];
        public override IServiceProvider Services { get; } = services;
        public override HttpMessageHandler Build() => PrimaryHandler;
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class UnreadableContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("The result only needs the status code.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
