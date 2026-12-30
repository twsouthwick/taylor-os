using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using TayOs.Provider.Google;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.Google.Tests;

internal static class GoogleTestServices
{

    public static HostApplicationBuilder CreateBuilder()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["GOOGLE_CLIENT_ID"] = "synthetic.apps.googleusercontent.com";
        builder.Configuration["GOOGLE_CLIENT_SECRET"] = "synthetic-secret";
        builder.TayOs.AddGoogle();
        return builder;
    }

    public static TFeature Bind<TFeature>(IServiceProvider services, HttpClient client, string accessToken = "token",
        bool isCurrentClient = true) where TFeature : class
    {
        // The provider saves its own row type through its public registration, as it does for every account the host binds.
        var row = ProviderAccountTestHost.DelegatedRow(tayOs => tayOs.AddGoogle(), ConnectedAccountProviders.Google, "subject");
        var context = new Context(services, new Tokens(accessToken), client, isCurrentClient, row);
        services.GetRequiredService<IFeatureChain<IAccountFeatureContext>>().AddFeaturesAsync(context, default)
            .AsTask().GetAwaiter().GetResult();
        return Assert.IsAssignableFrom<TFeature>(context.Host.Features.Get<TFeature>());
    }

    private sealed class Context(IServiceProvider services, IAccessTokenSource tokens, HttpClient http, bool isCurrentClient,
        object row) : IAccountFeatureContext
    {
        public IConnectedAccount Host { get; } = new Account();
        public IServiceProvider Services => services;
        public ConnectedAccountAccess Access => ConnectedAccountAccess.MailRead | ConnectedAccountAccess.CalendarRead;
        public Guid Revision => Guid.Empty;
        public IAccessTokenSource Tokens => tokens;
        public HttpClient Http => http;
        public bool IsCurrentClient => isCurrentClient;
        public bool Allows(Type feature) => true;
        public TRow? ProviderRow<TRow>() where TRow : class => row as TRow;
    }

    private sealed class Account : IConnectedAccount
    {
        public string Alias => "alias";
        public AccountProviderKind Provider => new(ConnectedAccountProviders.Google, "Gmail");
        public string DisplayName => "Synthetic";
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);
    }

    private sealed class Tokens(string accessToken) : IAccessTokenSource
    {
        public bool CanRetryRejected => false;
        public Task<string> GetAsync(CancellationToken ct) => Task.FromResult(accessToken);
        public Task<string> RefreshAsync(CancellationToken ct) => throw new InvalidOperationException("Unexpected refresh.");
    }
}
