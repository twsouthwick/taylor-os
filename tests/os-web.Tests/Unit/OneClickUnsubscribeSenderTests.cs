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
        var calls = 0;
        var sender = Sender(async (request, ct) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Url, request.RequestUri!.AbsoluteUri);
            Assert.Empty(request.Headers);
            var form = Assert.IsAssignableFrom<HttpContent>(request.Content);
            Assert.Equal("application/x-www-form-urlencoded", form.Headers.ContentType?.ToString());
            Assert.Equal("List-Unsubscribe=One-Click", await form.ReadAsStringAsync(ct));
            return new HttpResponseMessage(status)
            {
                Headers = { Location = new Uri("https://elsewhere.example.test/") },
                Content = new UnreadableContent()
            };
        });

        Assert.Equal(outcome, await sender.SendAsync(new Uri(Url), default));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("http://lists.example.test/u")]
    [InlineData("https://lists.example.test:8443/u")]
    [InlineData("https://127.0.0.1/u")]
    public async Task NonPublicOrNonDefaultHttpsEndpointsAreBlockedWithoutARequest(string endpoint)
    {
        var calls = 0;
        var sender = Sender((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });

        Assert.Equal(CleanupUnsubscribeOutcome.Blocked, await sender.SendAsync(new Uri(endpoint), default));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ABlockedConnectionIsReportedAndATransportFailureIsUnknown()
    {
        var calls = 0;
        Exception failure = new HttpRequestException("Synthetic rejection", new DestinationBlockedException("Not public"));
        var sender = Sender((_, _) =>
        {
            calls++;
            throw failure;
        });

        Assert.Equal(CleanupUnsubscribeOutcome.Blocked, await sender.SendAsync(new Uri(Url), default));
        failure = new HttpRequestException("Synthetic reset");
        Assert.Equal(CleanupUnsubscribeOutcome.Attempting, await sender.SendAsync(new Uri(Url), default));
        failure = new TaskCanceledException("Synthetic timeout");
        Assert.Equal(CleanupUnsubscribeOutcome.Attempting, await sender.SendAsync(new Uri(Url), default));
        Assert.Equal(3, calls);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        failure = new OperationCanceledException(cancelled.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.SendAsync(new Uri(Url), cancelled.Token));
    }

    [Fact]
    public void TheClientDialsThroughThePublicDestinationPolicyWithoutRedirectsCookiesOrProxy()
    {
        var services = Services(null);
        var options = services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<HttpClientFactoryOptions>>()
            .Get(IOneClickUnsubscribeSender.HttpClientName);
        var builder = new TestHandlerBuilder(services);
        foreach (var action in options.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        var handler = Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.ActivityHeadersPropagator);
        Assert.NotNull(handler.ConnectCallback);
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(IOneClickUnsubscribeSender.HttpClientName);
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
