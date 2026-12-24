using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Services;

/// <summary>
/// Lists the current owner's accounts whose configured provider supports an access area the account wasn't granted.
/// Accounts whose provider is no longer configured aren't listed: reconnecting them isn't possible.
/// </summary>
internal sealed class ConnectedAccountAccessGaps(ITayOsUser user, ConnectedAccountScopes scopes, ConnectedAccountSettings settings)
    : IConnectedAccountAccessGaps
{
    public async Task<IReadOnlyList<ConnectedAccountAccessGap>> ReadMissingAsync(ConnectedAccountAccess access, CancellationToken ct) =>
        [.. (await user.ReadAccountsAsync(ct))
            .Where(account => !account.Access.HasFlag(access)
                && settings.Find(account.Provider.Id) is not null
                && scopes.Supported(account.Provider.Id).HasFlag(access))
            .Select(account => new ConnectedAccountAccessGap(account.Alias, account.DisplayName, access))];
}

internal static class ConnectedAccountAccessGapsRegistration
{
    internal static IServiceCollection AddConnectedAccountAccessGaps(this IServiceCollection services)
    {
        services.TryAddSingleton<ConnectedAccountScopes>();
        services.TryAddScoped<IConnectedAccountAccessGaps, ConnectedAccountAccessGaps>();
        return services;
    }
}
