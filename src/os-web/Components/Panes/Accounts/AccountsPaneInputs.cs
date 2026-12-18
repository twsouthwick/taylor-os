using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Components.Panes.Accounts;

internal static class AccountsPaneInputs
{
    internal static IServiceCollection AddAccountsPaneInputs(this IServiceCollection services)
    {
        services.TryAddSingleton<IAccountsPaneSource, AccountsPaneSource>();
        return services;
    }

    private sealed class AccountsPaneSource(ConnectedAccountSettings settings, IConnectedAccountStore store) : IAccountsPaneSource
    {
        public IReadOnlyList<AccountProvider> EnabledProviders { get; } =
            settings.Enabled.Select(provider => new AccountProvider(provider.Label,
                $"{ConnectedAccountOAuth.RoutePrefix}/{provider.Provider}/connect")).ToArray();

        public async Task<PaneAccount[]> ListAsync(Guid ownerId, CancellationToken ct) =>
            (await store.ListAsync(ownerId, ct)).Select(account =>
            {
                var registration = settings.Find(account.Provider);
                var reconnect = registration is null ? null : $"{ConnectedAccountOAuth.RoutePrefix}/{account.Provider}/reconnect/{account.Id}";
                var calendar = account.Capabilities.HasFlag(ConnectedAccountCapabilities.Calendar);
                return new PaneAccount(account.DisplayName, ConnectedAccountSettings.Label(account.Provider), reconnect,
                    $"{ConnectedAccountOAuth.RoutePrefix}/remove/{account.Id}",
                    registration is { CleanupScopeList.Length: > 0 }
                        ? $"{ConnectedAccountOAuth.RoutePrefix}/{account.Provider}/enable-cleanup/{account.Id}" : null,
                    account.CleanupEnabled, calendar,
                    // A reconnect requests mail and calendar together, so it is how an older grant gains calendar.
                    !calendar && registration is { CalendarScopeList.Length: > 0 } ? reconnect : null);
            }).ToArray();
    }
}
