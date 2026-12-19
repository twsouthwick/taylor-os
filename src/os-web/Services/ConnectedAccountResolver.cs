using Microsoft.AspNetCore.Http.Features;

namespace TayOs.Services;

/// <summary>
/// Binds an owner's connected account for one job or request from its stored grant. Accounts aren't cached or shared:
/// each call reads the owner's own grant and binds a new token source and features.
/// </summary>
internal sealed class ConnectedAccountResolver(
    IConnectedAccountStore accounts,
    ConnectedAccountSettings settings,
    ConnectedAccountScopes scopes,
    IDelegatedTokenRefresher tokenRefresher,
    IHttpClientFactory http,
    IServiceProvider services,
    TimeProvider time,
    ILogger<ConnectedAccountResolver> logger) : IConnectedAccountResolver
{
    public async Task<IConnectedAccount?> GetAsync(Guid ownerId, string alias, CancellationToken ct)
    {
        var grant = await accounts.GetGrantAsync(ownerId, alias, ct);
        if (grant is null || grant.ConnectionId != alias || services.GetKeyedService<IAccountProvider>(grant.Provider) is not { } provider)
        {
            return null;
        }

        var client = http.CreateClient(SyncInboxJobHandler.HttpClientName);
        var tokens = new DelegatedAccessTokens(accounts, settings, tokenRefresher, time, logger, ownerId, grant, client);
        var features = new FeatureCollection();
        features.Set(new AccountFeatureSupport(provider.SupportedFeatures));
        provider.BindFeatures(new AccountBinding(ownerId, grant, tokens, client, scopes, services), features);
        return new ConnectedAccount(ownerId, alias, provider.Kind,
            string.IsNullOrEmpty(grant.DisplayName) ? provider.Kind.Label : grant.DisplayName, new ReadOnlyFeatureCollection(features));
    }
}

internal sealed record ConnectedAccount(Guid OwnerId, string Alias, AccountProviderKind Provider, string DisplayName,
    IFeatureCollection Features) : IConnectedAccount
{
    public override string ToString() => $"{nameof(ConnectedAccount)} {{ {Provider} }}";
}
