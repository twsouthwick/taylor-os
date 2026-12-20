using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Providers.Microsoft.Tests;

internal static class MicrosoftTestServices
{
    public const string ClientId = "ca4aef05-12ec-4a74-b1fa-6b18571f6a1a";
    public const string CalendarClient = "GraphCalendarProvider";
    public const string CalendarWriteClient = "GraphCalendarChanges";

    public static HostApplicationBuilder CreateBuilder()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["GRAPH_CLIENT_ID"] = ClientId;
        builder.Configuration["GRAPH_CLIENT_SECRET"] = "synthetic-secret";
        builder.Configuration["GRAPH_TENANT_ID"] = "common";
        builder.TayOs.AddMicrosoft();
        return builder;
    }

    /// <summary>Binds the Graph provider's features for a synthetic account, as the host does for a connected account.</summary>
    public static IFeatureCollection Features(IServiceProvider services, HttpClient client, IAccessTokenSource tokens,
        string connectionId = "alias", string providerAccountId = "subject", bool cleanupEnabled = false,
        bool isCurrentClient = true)
    {
        var provider = services.GetRequiredKeyedService<IAccountProvider>(ConnectedAccountProviders.Graph);
        var features = new FeatureCollection();
        provider.BindFeatures(new AccountBinding(
            new(connectionId, ConnectedAccountProviders.Graph, providerAccountId, Guid.Empty,
                new("access", "refresh", DateTimeOffset.UnixEpoch, isCurrentClient ? ClientId : Guid.NewGuid().ToString("D")), [],
                CleanupEnabled: cleanupEnabled,
                Capabilities: ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar),
            tokens, client, _ => true, services, isCurrentClient), features);
        return features;
    }

    public static TFeature Bind<TFeature>(IServiceProvider services, HttpClient client, string accessToken = "token",
        string connectionId = "alias", string providerAccountId = "subject", bool isCurrentClient = true) where TFeature : class =>
        Bind<TFeature>(services, client, new TestTokens(accessToken), connectionId, providerAccountId, isCurrentClient);

    public static TFeature Bind<TFeature>(IServiceProvider services, HttpClient client, IAccessTokenSource tokens,
        string connectionId = "alias", string providerAccountId = "subject", bool isCurrentClient = true) where TFeature : class =>
        Assert.IsAssignableFrom<TFeature>(
            Features(services, client, tokens, connectionId, providerAccountId, isCurrentClient: isCurrentClient).Get<TFeature>());

    /// <summary>An account client that fails the test: features that must use a named client never send through it.</summary>
    public static HttpClient UnusedAccountClient(string feature) =>
        new(new ThrowingHandler($"{feature} must use its named HTTP client."));

    public sealed class TestTokens(Func<string> next) : IAccessTokenSource
    {
        public TestTokens(string accessToken) : this(() => accessToken)
        {
        }

        public bool CanRetryRejected => false;
        public Task<string> GetAsync(CancellationToken ct) => Task.FromResult(next());
        public Task<string> RefreshAsync(CancellationToken ct) => throw new InvalidOperationException("Unexpected refresh.");
    }

    public sealed class HtmlToText(Func<string, string> convert) : IHtmlToText
    {
        public string Convert(string html) => convert(html);
    }

    private sealed class ThrowingHandler(string message) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(message);
    }
}
