using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Google;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Google.Tests;

internal static class GoogleTestServices
{
    private const string ClientId = "synthetic.apps.googleusercontent.com";

    public static HostApplicationBuilder CreateBuilder()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["GOOGLE_CLIENT_ID"] = ClientId;
        builder.Configuration["GOOGLE_CLIENT_SECRET"] = "synthetic-secret";
        builder.TayOs.AddGoogle();
        return builder;
    }

    public static TFeature Bind<TFeature>(IServiceProvider services, HttpClient client, string accessToken = "token",
        bool isCurrentClient = true) where TFeature : class
    {
        var provider = services.GetRequiredKeyedService<IAccountProvider>(ConnectedAccountProviders.Google);
        var features = new FeatureCollection();
        provider.BindFeatures(new AccountBinding(
            new("alias", ConnectedAccountProviders.Google, "subject", Guid.Empty,
                new(accessToken, "refresh", DateTimeOffset.UnixEpoch,
                    isCurrentClient ? ClientId : "previous.apps.googleusercontent.com"), [],
                Capabilities: ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar),
            new Tokens(accessToken), client, _ => true, services, isCurrentClient), features);
        return Assert.IsAssignableFrom<TFeature>(features.Get<TFeature>());
    }

    private sealed class Tokens(string accessToken) : IAccessTokenSource
    {
        public bool CanRetryRejected => false;
        public Task<string> GetAsync(CancellationToken ct) => Task.FromResult(accessToken);
        public Task<string> RefreshAsync(CancellationToken ct) => throw new InvalidOperationException("Unexpected refresh.");
    }
}
