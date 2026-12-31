using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CalendarHttpPolicyTests
{
    [Theory]
    [InlineData(TestAccountProviders.GraphCalendarClient, "GET", HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData(TestAccountProviders.GoogleCalendarClient, "GET", HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData(TestAccountProviders.GraphCalendarClient, "GET", HttpStatusCode.TooManyRequests, 1)]
    [InlineData(TestAccountProviders.GraphCalendarClient, "POST", HttpStatusCode.ServiceUnavailable, 1)]
    [InlineData(TestAccountProviders.GraphCalendarWriteClient, "GET", HttpStatusCode.ServiceUnavailable, 1)]
    [InlineData(TestAccountProviders.GraphCalendarWriteClient, "PATCH", HttpStatusCode.ServiceUnavailable, 1)]
    public async Task OnlySafeCalendarReadsRetryTransientFailures(string name, string method, HttpStatusCode status, int attempts)
    {
        // Arrange
        var calls = 0;
        var builder = WebApplication.CreateBuilder().UseSettings(new Dictionary<string, string?>
        {
            ["GRAPH_CLIENT_ID"] = "ca4aef05-12ec-4a74-b1fa-6b18571f6a1a",
            ["GRAPH_CLIENT_SECRET"] = "synthetic-secret",
            ["GRAPH_TENANT_ID"] = "common",
            ["GOOGLE_CLIENT_ID"] = "synthetic.apps.googleusercontent.com",
            ["GOOGLE_CLIENT_SECRET"] = "synthetic-secret",
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = "https://accounts.example.test"
        });
        builder.RegisterTestAccountProviders();
        builder.TayOs.AddCalendar();
        builder.AddConnectedAccounts();
        var services = builder.Services;
        services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new ScriptedTransport(
            () => Interlocked.Increment(ref calls) == 1 ? status : HttpStatusCode.OK));
        services.PostConfigureAll<HttpStandardResilienceOptions>(options =>
        {
            options.Retry.Delay = TimeSpan.Zero;
            options.Retry.UseJitter = false;
        });
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        using var request = new HttpRequestMessage(new HttpMethod(method), "https://calendar.example.test/");

        // Act
        using var response = await client.SendAsync(request);

        // Assert
        Assert.Equal(attempts, calls);
        Assert.Equal(attempts == 1 ? status : HttpStatusCode.OK, response.StatusCode);
    }

    private sealed class ScriptedTransport(Func<HttpStatusCode> status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status()) { RequestMessage = request });
    }
}
