using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.GitHub.Tests;

internal static class GitHubTestServices
{
    public const string ProviderId = "github";

    public static HostApplicationBuilder CreateBuilder(string? clientId = "Ov23liSynthetic00000", string? secret = "synthetic-secret",
        HttpMessageHandler? api = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["GITHUB_CLIENT_ID"] = clientId;
        builder.Configuration["GITHUB_CLIENT_SECRET"] = secret;
        builder.TayOs.AddGitHub();
        if (api is not null)
        {
            // The host configures every registered provider client; this stands in for that with a scripted transport.
            foreach (var client in builder.Services.Where(service => service.ImplementationInstance is ProviderHttpClient)
                .Select(service => (ProviderHttpClient)service.ImplementationInstance!).ToArray())
            {
                builder.Services.AddHttpClient(client.Name).ConfigurePrimaryHttpMessageHandler(() => api);
            }
        }
        return builder;
    }

    public static AccountProviderConfiguration ReadConfiguration(HostApplicationBuilder builder, IServiceProvider services) =>
        Assert.Single(services.GetServices<AccountProviderDefinition>(), provider => provider.Kind.Id == ProviderId)
            .ReadConfiguration(key => builder.Configuration[key]);

    /// <summary>Runs the account feature chain for a GitHub row, or for another provider's row, and returns the bound features.</summary>
    public static IFeatureCollection Bind(IServiceProvider services, bool gitHubRow = true, string accessToken = "token",
        bool isCurrentClient = true, ConnectedAccountAccess? access = null)
    {
        var row = gitHubRow
            ? ProviderAccountTestHost.DelegatedRow(tayOs => tayOs.AddGitHub(), ProviderId, "12345")
            : new OtherRow();
        var context = new Context(services, new Tokens(accessToken), isCurrentClient, row,
            access ?? NotificationsAccountAccess.Read);
        services.GetRequiredService<IFeatureChain<IAccountFeatureContext>>().AddFeaturesAsync(context, default)
            .AsTask().GetAwaiter().GetResult();
        return context.Host.Features;
    }

    /// <summary>Calls the provider's internal API client, which has no public contract until a module needs one.</summary>
    public static async Task<JsonDocument> GetAsync(IFeatureCollection features, string path)
    {
        var api = Assert.Single(features, feature => feature.Key.Name == "GitHubApi").Value;
        var get = api.GetType().GetMethod("GetAsync", BindingFlags.Public | BindingFlags.Instance)!;
        try
        {
            return await (Task<JsonDocument>)get.Invoke(api, [path, CancellationToken.None])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    private sealed class OtherRow;

    private sealed class Context(IServiceProvider services, IAccessTokenSource tokens, bool isCurrentClient, object row,
        ConnectedAccountAccess access)
        : IAccountFeatureContext
    {
        public IConnectedAccount Host { get; } = new Account();
        public IServiceProvider Services => services;
        public ConnectedAccountAccess Access => access;
        public Guid Revision => Guid.Empty;
        public IAccessTokenSource Tokens => tokens;
        public HttpClient Http => throw new InvalidOperationException("GitHub uses its named API client.");
        public bool IsCurrentClient => isCurrentClient;
        public bool Allows(Type feature) => services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>().Value.Requests
            .Any(request => request.Provider == ProviderId && access.Contains(request.Access) && request.Features.Contains(feature));
        public TRow? ProviderRow<TRow>() where TRow : class => row as TRow;
    }

    private sealed class Account : IConnectedAccount
    {
        public string Alias => "alias";
        public AccountProviderKind Provider => new(ProviderId, "GitHub");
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
