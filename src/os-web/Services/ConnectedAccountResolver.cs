using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;
using TayOs.Models;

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
    IOwnerChanges changes,
    ILogger<ConnectedAccountResolver> logger) : IConnectedAccountResolver, IConnectedAccountBinder
{
    public async Task<IConnectedAccount?> GetAsync(Guid ownerId, string alias, CancellationToken ct)
    {
        // Watch before reading, so a reconnect or setting change that commits during the read still fires the token.
        var changed = changes.Watch(ownerId, ChangeTopic.Account(alias));
        var grant = await accounts.GetGrantAsync(ownerId, alias, ct);
        return grant is null || grant.ConnectionId != alias ? null : Bind(ownerId, grant, changed);
    }

    public IConnectedAccount? Bind(Guid ownerId, AccountGrant grant) =>
        Bind(ownerId, grant, changes.Watch(ownerId, ChangeTopic.Account(grant.ConnectionId)));

    private IConnectedAccount? Bind(Guid ownerId, AccountGrant grant, IChangeToken changed)
    {
        if (services.GetKeyedService<IAccountProvider>(grant.Provider) is not { } provider)
        {
            return null;
        }

        var client = http.CreateClient(SyncInboxJobHandler.HttpClientName);
        var tokens = new DelegatedAccessTokens(accounts, settings, tokenRefresher, time, logger, ownerId, grant, client);
        var features = new FeatureCollection();
        features.Set(new AccountFeatureSupport(provider.SupportedFeatures));
        provider.BindFeatures(
            new AccountBinding(ownerId, grant, tokens, client, scopes, services, settings.Find(grant.Provider)), features);
        return new ConnectedAccount(ownerId, grant.ConnectionId, provider.Kind,
            string.IsNullOrEmpty(grant.DisplayName) ? provider.Kind.Label : grant.DisplayName, new ReadOnlyFeatureCollection(features), changed);
    }

    /// <summary>Registers the resolver for both the public lookup and grant-based binding.</summary>
    public static IServiceCollection Register(IServiceCollection services)
    {
        services.TryAddScoped<ConnectedAccountResolver>();
        services.TryAddScoped<IConnectedAccountResolver>(provider => provider.GetRequiredService<ConnectedAccountResolver>());
        services.TryAddScoped<IConnectedAccountBinder>(provider => provider.GetRequiredService<ConnectedAccountResolver>());
        return services;
    }
}

/// <summary>
/// Binds an account from a grant the caller already read, for jobs that also fence their writes on that grant's revision.
/// The caller must have read <paramref name="grant"/> for <paramref name="ownerId"/>. The account's change token starts
/// at binding, so a change between that read and binding is caught by the revision fence rather than the token.
/// </summary>
internal interface IConnectedAccountBinder
{
    /// <summary>Returns the bound account, or null when no provider is registered for the grant.</summary>
    IConnectedAccount? Bind(Guid ownerId, AccountGrant grant);
}

internal sealed record ConnectedAccount(Guid OwnerId, string Alias, AccountProviderKind Provider, string DisplayName,
    IFeatureCollection Features, IChangeToken ChangeToken) : IConnectedAccount
{
    public override string ToString() => $"{nameof(ConnectedAccount)} {{ {Provider} }}";
}
