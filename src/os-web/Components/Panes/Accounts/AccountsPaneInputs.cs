using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Components.Panes.Accounts;

internal static class AccountsPaneInputs
{
    internal static IServiceCollection AddAccountsPaneInputs(this IServiceCollection services)
    {
        services.AddOptions<ConnectedAccountScopeOptions>();
        services.TryAddSingleton<ConnectedAccountScopes>();
        services.TryAddScoped<IAccountsPaneSource, AccountsPaneSource>();
        return services;
    }

    private sealed class AccountsPaneSource(ConnectedAccountSettings settings, ConnectedAccountScopes scopes, ITayOsUser user) : IAccountsPaneSource
    {
        private readonly Dictionary<string, AccountProvider> _providers = settings.Enabled
            .Where(provider => scopes.Supported(provider.ProviderId) != ConnectedAccountAccess.None)
            .ToDictionary(provider => provider.ProviderId, provider => new AccountProvider(provider.Provider.Kind.Label,
                $"{ConnectedAccountOAuth.RoutePrefix}/{provider.ProviderId}/connect",
                scopes.Areas(provider.ProviderId).Select(area => new AccountAccessArea(area.Access, area.Scopes)).ToArray(),
                provider.Provider.SignInScopes, provider.Provider.PermissionsUrl)
                { PersonalPermissionsUrl = provider.Provider.PersonalPermissionsUrl });

        public IReadOnlyList<AccountProvider> EnabledProviders => [.. _providers.Values];

        public async Task<PaneAccount[]> ListAsync(CancellationToken ct)
        {
            var accounts = await user.Accounts.ListAsync(ct);
            return accounts.Select(account =>
            {
                var provider = _providers.GetValueOrDefault(account.Provider);
                var changeAccess = provider is null ? null : $"{ConnectedAccountOAuth.RoutePrefix}/{account.Provider}/reconnect/{account.Alias}";
                return new PaneAccount(account.Alias, account.DisplayName, settings.Label(account.Provider), changeAccess,
                    $"{ConnectedAccountOAuth.RoutePrefix}/remove/{account.Alias}", account.Access, provider);
            }).ToArray();
        }
    }
}
