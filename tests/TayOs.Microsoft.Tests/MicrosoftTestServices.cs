using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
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

    /// <summary>Runs the account chain for a synthetic Outlook account, as the host does for a connected account.</summary>
    public static IFeatureCollection Features(IServiceProvider services, HttpClient client, IAccessTokenSource tokens,
        string connectionId = "alias", string providerAccountId = "subject",
        bool isCurrentClient = true, Func<Type, bool>? allows = null, bool matchingProvider = true)
    {
        // The row type is internal to the provider, as it is for every account the host binds.
        var rowType = typeof(MicrosoftExtensions).Assembly.GetType("TayOs.Providers.Microsoft.MicrosoftAccountRow", true)!;
        var row = Activator.CreateInstance(rowType)!;
        rowType.GetProperty("ProviderAccountId")!.SetValue(row, providerAccountId);
        var context = new Context(services, new Account(connectionId), tokens, client, isCurrentClient,
            matchingProvider ? row : new object(), allows);
        services.GetRequiredService<IFeatureChain<IAccountFeatureContext>>().AddFeaturesAsync(context, default)
            .AsTask().GetAwaiter().GetResult();
        return context.Host.Features;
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

    private sealed class Context(IServiceProvider services, IConnectedAccount account, IAccessTokenSource tokens, HttpClient http,
        bool isCurrentClient, object row, Func<Type, bool>? allows) : IAccountFeatureContext
    {
        public IConnectedAccount Host => account;
        public IServiceProvider Services => services;
        public ConnectedAccountAccess Access => ConnectedAccountAccess.MailRead | ConnectedAccountAccess.CalendarRead;
        public Guid Revision => Guid.Empty;
        public IAccessTokenSource Tokens => tokens;
        public HttpClient Http => http;
        public bool IsCurrentClient => isCurrentClient;
        public bool Allows(Type feature) => allows?.Invoke(feature) ?? true;
        public TRow? ProviderRow<TRow>() where TRow : class => row as TRow;
    }

    private sealed class Account(string alias) : IConnectedAccount
    {
        public string Alias => alias;
        public AccountProviderKind Provider => new(ConnectedAccountProviders.Graph, "Outlook");
        public string DisplayName => "Synthetic";
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);
    }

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
