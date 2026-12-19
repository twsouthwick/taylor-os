using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Trace;
using StackExchange.Redis;
using TayOs.Components.Panes.News;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class ServiceDefaultsTests
{
    [Fact]
    public async Task ReadinessReturnsOnlyAggregateStatusWhileLivenessIgnoresDependencies()
    {
        var builder = CreateBuilder();
        builder.AddServiceDefaults();
        builder.Services.AddHealthChecks().AddCheck("dependency", () => HealthCheckResult.Unhealthy("synthetic private detail"));
        await using var app = builder.Build();
        app.UseStatusCodePagesWithReExecute("/not-found");
        app.MapDefaultEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var live = await client.GetAsync("/alive");
        using var ready = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal("Healthy", await live.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal("Unhealthy", await ready.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DatabaseReadinessBoundsAStalledHandshakeWithoutReturningConnectionDetails()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var builder = CreateBuilder();
        builder.Configuration["ConnectionStrings:taylordb"] =
            $"Host=127.0.0.1;Port={((IPEndPoint)listener.LocalEndpoint).Port};Username=probe;SSL Mode=Disable;Timeout=30";
        var check = new TaylorOsDatabaseHealthCheck(builder.Configuration);
        using var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var readiness = check.CheckHealthAsync(new HealthCheckContext(), default);
        using var connection = await listener.AcceptTcpClientAsync(testDeadline.Token);
        var result = await readiness.WaitAsync(testDeadline.Token);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Null(result.Description);
        Assert.Null(result.Exception);
    }

    [Fact]
    public async Task ServerSpansKeepRouteTemplatesButNotRequestDetails()
    {
        var builder = CreateBuilder();
        var trace = ActivityTraceId.CreateRandom();
        var span = new TaskCompletionSource<Activity>(TaskCreationOptions.RunContinuationsAsynchronously);
        ConfigureSyntheticTelemetry(builder, trace, span);
        await using var app = builder.Build();
        app.MapGet("/sample/{id}", () => "Synthetic response");
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://private.example.test");
        client.DefaultRequestHeaders.Add("User-Agent", "synthetic-private-agent");
        client.DefaultRequestHeaders.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
        using var response = await client.GetAsync("/sample/synthetic-private-id?code=synthetic-secret");
        var activity = await span.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("GET /sample/{id}", activity.DisplayName);
        Assert.Equal(["http.request.method", "http.response.status_code", "http.route"],
            activity.TagObjects.Select(tag => tag.Key).Order());
        Assert.Empty(activity.Events);
        Assert.Null(activity.StatusDescription);
    }

    [Fact]
    public async Task OptionalRedisDoesNotAffectReadinessOrExportItsSpans()
    {
        var builder = CreateBuilder();
        var trace = ActivityTraceId.CreateRandom();
        var redisSpan = new TaskCompletionSource<Activity>(TaskCreationOptions.RunContinuationsAsynchronously);
        ConfigureSyntheticTelemetry(builder, trace, redisSpan);
        builder.Configuration["ConnectionStrings:cache"] = "127.0.0.1:1";
        Assert.True(builder.AddTayOsSharedCache());
        var cache = Substitute.For<IConnectionMultiplexer>();
        cache.GetEndPoints(configuredOnly: true).Returns(_ =>
            throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Synthetic Redis outage."));
        builder.Services.AddSingleton(cache);

        await using var app = builder.Build();
        app.MapDefaultEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var redis = new ActivitySource("OpenTelemetry.Instrumentation.StackExchangeRedis");
        var parent = new ActivityContext(trace, ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        using (redis.StartActivity("synthetic Redis operation", ActivityKind.Client, parent)) { }
        Assert.False(redisSpan.Task.IsCompleted);
    }

    [Fact]
    public async Task NewsBrowserResolvesTheAspireReferenceWithoutReplayingTheWrite()
    {
        var builder = CreateBuilder();
        builder.Configuration["NewsBrowser:Url"] = "http://news-browser";
        builder.Configuration["NewsBrowser:Key"] = "synthetic";
        builder.Configuration["services:news-browser:http:0"] = "http://127.0.0.1:12456";
        builder.AddServiceDefaults();
        NewsPublisherCatalog.AddNewsPublishers(builder.Services);
        NewsBrowserClient.AddNewsBrowser(builder.Services);
        var requests = 0;
        builder.Services.AddHttpClient(NewsBrowserClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new StubTransport(request =>
            {
                requests++;
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("http://127.0.0.1:12456/sign-in", request.RequestUri!.AbsoluteUri);
                return new(HttpStatusCode.ServiceUnavailable);
            }));
        await using var app = builder.Build();
        var worker = app.Services.GetRequiredService<INewsBrowserWorker>();

        await Assert.ThrowsAsync<FeedInputException>(() => worker.StartAsync(
            new("https://publisher.example.test/sign-in", ["https://publisher.example.test"], "publisher.example.test"), default));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task PublicNewsUsesItsFactoryClientAndLeavesRetryAfterToTheFetcher()
    {
        var builder = CreateBuilder();
        builder.AddServiceDefaults();
        var time = new FakeTimeProvider();
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Services.AddNewsPaneInputs();
        var requests = 0;
        builder.Services.AddHttpClient(PublicHttpFetcher.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new StubTransport(request =>
            {
                requests++;
                Assert.Equal("https://publisher.example.test/robots.txt", request.RequestUri!.AbsoluteUri);
                return new(HttpStatusCode.ServiceUnavailable)
                {
                    Headers = { RetryAfter = new(TimeSpan.FromMinutes(2)) }
                };
            }));
        await using var app = builder.Build();
        var fetcher = app.Services.GetRequiredService<PublicHttpFetcher>();
        var feed = new Uri("https://publisher.example.test/feed");

        var failure = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(feed, default));
        Assert.Contains("crawl policy could not be checked (HTTP 503)", failure.Message);
        time.Advance(TimeSpan.FromSeconds(1));
        var backedOff = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(feed, default));

        Assert.Contains("requested a pause", backedOff.Message);
        Assert.Equal(1, requests);
    }

    private static WebApplicationBuilder CreateBuilder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = null;
        return builder;
    }

    private static void ConfigureSyntheticTelemetry(WebApplicationBuilder builder, ActivityTraceId trace,
        TaskCompletionSource<Activity> span)
    {
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:4318";
        builder.AddServiceDefaults();
        builder.Services.Configure<OtlpExporterOptions>(options =>
        {
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
            options.HttpClientFactory = () => new HttpClient(new StubTransport(_ => new(HttpStatusCode.OK)));
        });
        builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddProcessor(new CaptureSpan(trace, span)));
    }

    private sealed class CaptureSpan(ActivityTraceId trace, TaskCompletionSource<Activity> span) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity activity)
        {
            if (activity.TraceId == trace)
            {
                span.TrySetResult(activity);
            }
        }
    }

    private sealed class StubTransport(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }
}
