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
        services.TryAddSingleton<IAccountsPaneSource, AccountsPaneSource>();
        return services;
    }

    private sealed class AccountsPaneSource(ConnectedAccountSettings settings, ConnectedAccountScopes scopes, IConnectedAccountStore store) : IAccountsPaneSource
    {
        public IReadOnlyList<AccountProvider> EnabledProviders { get; } =
            settings.Enabled.Select(provider => new AccountProvider(provider.Label,
                $"{ConnectedAccountOAuth.RoutePrefix}/{provider.Provider}/connect",
                scopes.HasOptional(provider.Provider) ? $"{ConnectedAccountOAuth.RoutePrefix}/{provider.Provider}/connect-mail" : null)).ToArray();

        public async Task<PaneAccount[]> ListAsync(Guid ownerId, CancellationToken ct) =>
            (await store.ListAsync(ownerId, ct)).Select(account =>
            {
                var registration = settings.Find(account.Provider);
                var reconnect = registration is null ? null : $"{ConnectedAccountOAuth.RoutePrefix}/{account.Provider}/reconnect/{account.Id}";
                var calendar = account.Capabilities.HasFlag(ConnectedAccountCapabilities.Calendar);
                var offerCalendar = !calendar && registration is not null && scopes.Supports(account.Provider, ConnectedAccountCapabilities.Calendar);
                return new PaneAccount(account.DisplayName, ConnectedAccountSettings.Label(account.Provider), reconnect,
                    $"{ConnectedAccountOAuth.RoutePrefix}/remove/{account.Id}",
                    registration is not null && scopes.Cleanup(account.Provider).Length > 0
                        ? $"{ConnectedAccountOAuth.RoutePrefix}/{account.Provider}/enable-cleanup/{account.Id}" : null,
                    account.CleanupEnabled, calendar,
                    // A reconnect requests mail and calendar together, so it is how an older grant gains calendar.
                    offerCalendar ? reconnect : null,
                    // Renews mail access for owners who can't grant calendar access.
                    offerCalendar ? $"{ConnectedAccountOAuth.RoutePrefix}/{account.Provider}/reconnect-mail/{account.Id}" : null);
            }).ToArray();
    }
}
