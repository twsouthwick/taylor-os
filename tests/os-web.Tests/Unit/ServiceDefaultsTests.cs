using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Trace;
using StackExchange.Redis;
using TayOs.Data;
using TayOs.ServiceDefaults;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class ServiceDefaultsTests
{
    [Fact]
    public async Task ReadinessReturnsOnlyAggregateStatusWhileLivenessIgnoresDependencies()
    {
        // Arrange
        var builder = CreateBuilder();
        builder.AddServiceDefaults();
        builder.Services.AddHealthChecks().AddCheck("dependency", () => HealthCheckResult.Unhealthy("synthetic private detail"));
        await using var app = builder.Build();
        app.UseStatusCodePagesWithReExecute("/not-found");
        app.MapDefaultEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();

        // Act
        using var live = await client.GetAsync("/alive");
        using var ready = await client.GetAsync("/health");
        var liveBody = await live.Content.ReadAsStringAsync();
        var readyBody = await ready.Content.ReadAsStringAsync();

        // Assert
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal("Healthy", liveBody);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal("Unhealthy", readyBody);
    }

    [Fact]
    public async Task DatabaseReadinessBoundsAStalledHandshakeWithoutReturningConnectionDetails()
    {
        // Arrange
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var settings = new ConfigurationManager
        {
            ["ConnectionStrings:taylordb"] =
                $"Host=127.0.0.1;Port={((IPEndPoint)listener.LocalEndpoint).Port};Username=probe;SSL Mode=Disable;Timeout=30"
        };
        var registrations = new ServiceCollection().AddLogging();
        registrations.AddPostgresHealthCheck(settings);
        await using var services = registrations.BuildServiceProvider();
        using var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act
        var readiness = services.GetRequiredService<HealthCheckService>().CheckHealthAsync(testDeadline.Token);
        using var connection = await listener.AcceptTcpClientAsync(testDeadline.Token);
        var result = (await readiness.WaitAsync(testDeadline.Token)).Entries["postgres"];

        // Assert
        var registration = Assert.Single(services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations);
        Assert.Equal(TimeSpan.FromSeconds(3), registration.Timeout);
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Null(result.Description);
        Assert.Null(result.Exception);
    }

    [Fact]
    public async Task ServerSpansKeepRouteTemplatesButNotRequestDetails()
    {
        // Arrange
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

        // Act
        using var response = await client.GetAsync("/sample/synthetic-private-id?code=synthetic-secret");
        var activity = await span.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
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
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(null);
        var trace = ActivityTraceId.CreateRandom();
        var redisSpan = new TaskCompletionSource<Activity>(TaskCreationOptions.RunContinuationsAsynchronously);
        ConfigureSyntheticTelemetry(builder, trace, redisSpan);
        builder.Configuration["ConnectionStrings:cache"] = "127.0.0.1:1";
        builder.AddSharedCache();
        var cache = Substitute.For<IConnectionMultiplexer>();
        cache.GetEndPoints(configuredOnly: true).Returns(_ =>
            throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Synthetic Redis outage."));
        builder.Services.AddSingleton(cache);

        using var host = builder.Build();
        await host.StartAsync();
        using var redis = new ActivitySource("OpenTelemetry.Instrumentation.StackExchangeRedis");
        var parent = new ActivityContext(trace, ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);

        // Act
        using (redis.StartActivity("synthetic Redis operation", ActivityKind.Client, parent)) { }
        var readiness = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        // Assert
        Assert.Equal(HealthStatus.Healthy, readiness.Status);
        Assert.False(redisSpan.Task.IsCompleted);
    }

    private static WebApplicationBuilder CreateBuilder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = null;
        return builder;
    }

    private static void ConfigureSyntheticTelemetry(IHostApplicationBuilder builder, ActivityTraceId trace,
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
