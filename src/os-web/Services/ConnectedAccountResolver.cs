using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;
using TayOs.Models;

namespace TayOs.Services;

/// <summary>
/// Binds the current user's connected account for one job or request from its stored grant. Accounts aren't cached or
/// shared: each call reads the user's own grant and binds a new token source and features.
/// </summary>
internal sealed class ConnectedAccountResolver(
    IConnectedAccountStore accounts,
    ConnectedAccountSettings settings,
    ConnectedAccountScopes scopes,
    IDelegatedTokenRefresher tokenRefresher,
    IHttpClientFactory http,
    IServiceProvider services,
    TimeProvider time,
    IOwnerChanges changes,
    ILogger<ConnectedAccountResolver> logger) : IUserAccounts, IConnectedAccountBinder
{
    public async Task<IReadOnlyList<ConnectedAccountSummary>> ListAsync(CancellationToken ct) =>
        (await accounts.ListAsync(ct)).Select(account => new ConnectedAccountSummary(
            account.Id, account.Provider, account.DisplayName, account.CleanupEnabled, account.Capabilities)).ToArray();

    public async Task<IConnectedAccount?> GetAsync(string alias, CancellationToken ct)
    {
        // Watch before reading, so a reconnect or setting change that commits during the read still fires the token.
        var changed = changes.Watch(ChangeTopic.Account(alias));
        var grant = await accounts.GetGrantAsync(alias, ct);
        return grant is null || grant.ConnectionId != alias ? null : Bind(grant, changed);
    }

    public IConnectedAccount? Bind(AccountGrant grant) => Bind(grant, changes.Watch(ChangeTopic.Account(grant.ConnectionId)));

    private IConnectedAccount? Bind(AccountGrant grant, IChangeToken changed)
    {
        if (services.GetKeyedService<IAccountProvider>(grant.Provider) is not { } provider)
        {
            return null;
        }

        var client = http.CreateClient(SyncInboxJobHandler.HttpClientName);
        var tokens = new DelegatedAccessTokens(accounts, settings, tokenRefresher, time, logger, grant, client);
        var features = new FeatureCollection();
        features.Set(new FeatureSupport(provider.Kind.Label, provider.SupportedFeatures));
        var isCurrentClient = settings.Find(grant.Provider)?.Provider.ClientId == grant.Tokens.ClientId;
        provider.BindFeatures(new AccountBinding(grant, tokens, client, feature => scopes.Allows(grant, feature), services,
            isCurrentClient), features);
        return new ConnectedAccount(grant.ConnectionId, provider.Kind,
            string.IsNullOrEmpty(grant.DisplayName) ? provider.Kind.Label : grant.DisplayName, new ReadOnlyFeatureCollection(features), changed);
    }

}

internal static class ConnectedAccountResolverExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers account binding, and the token refresher it uses, for the user feature and for jobs that already have a grant.</summary>
        public IServiceCollection AddConnectedAccountResolver()
        {
            services.TryAddSingleton<IDelegatedTokenRefresher, DelegatedTokenRefresher>();
            services.TryAddScoped<ConnectedAccountResolver>();
            services.TryAddScoped<IConnectedAccountBinder>(provider => provider.GetRequiredService<ConnectedAccountResolver>());
            return services;
        }
    }
}

/// <summary>
/// Binds an account from a grant the caller already read, for jobs that also fence their writes on that grant's revision.
/// The caller must have read <paramref name="grant"/> in the same user scope. The account's change token starts
/// at binding, so a change between that read and binding is caught by the revision fence rather than the token.
/// </summary>
internal interface IConnectedAccountBinder
{
    /// <summary>Returns the bound account, or null when no provider is registered for the grant.</summary>
    IConnectedAccount? Bind(AccountGrant grant);
}

internal sealed record ConnectedAccount(string Alias, AccountProviderKind Provider, string DisplayName,
    IFeatureCollection Features, IChangeToken ChangeToken) : IConnectedAccount
{
    public override string ToString() => $"{nameof(ConnectedAccount)} {{ {Provider} }}";
}
