using System.Net;
using TayOs.Services.News;

namespace TayOs.Tests.Infrastructure;

/// <summary>News's fetcher over scripted responses, for the tests that still construct News's services directly.</summary>
internal static class TestFetchers
{
    internal static PublicHttpFetcher FakeFetcher(Func<Uri, HttpResponseMessage> respond, TimeProvider? timeProvider = null) =>
        FakeFetcher((request, _) => Task.FromResult(respond(request.RequestUri!)), timeProvider: timeProvider);

    internal static PublicHttpFetcher FakeFetcher(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond,
        bool serveRobots = false, TimeSpan? minimumSpacing = null, TimeProvider? timeProvider = null) =>
        new(new HttpClient(new Handler((request, ct) => !serveRobots && request.RequestUri!.AbsolutePath == "/robots.txt"
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
            : respond(request, ct))), timeProvider ?? TimeProvider.System, minimumSpacing ?? TimeSpan.Zero);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
