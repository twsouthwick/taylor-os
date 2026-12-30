using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Services;

/// <summary>
/// Lists the user's accounts whose configured provider supports an access area the account wasn't granted. Accounts whose
/// provider is no longer configured aren't listed: reconnecting them isn't possible. Its <see cref="Link"/> sets it on each
/// user; read it with <c>user.Features.Get&lt;IConnectedAccountAccessGaps&gt;()</c>.
/// </summary>
internal sealed class ConnectedAccountAccessGaps(ITayOsUser user, ConnectedAccountScopes scopes, ConnectedAccountSettings settings)
    : IConnectedAccountAccessGaps
{
    public async Task<IReadOnlyList<ConnectedAccountAccessGap>> ReadMissingAsync(ConnectedAccountAccess access, CancellationToken ct) =>
        [.. (await user.ReadAccountsAsync(ct))
            .Where(account => !account.Access.Contains(access)
                && settings.Find(account.Provider.Id) is not null
                && scopes.Supported(account.Provider.Id).Contains(access))
            .Select(account => new ConnectedAccountAccessGap(account.Alias, account.DisplayName, access)
                { AccessLabel = access.Ids.Length == 1 ? scopes.Area(access.Ids[0])?.Label : null })];

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set<IConnectedAccountAccessGaps>(
                ActivatorUtilities.CreateInstance<ConnectedAccountAccessGaps>(context.Services, context.Host));
            return next();
        }
    }
}

internal static class ConnectedAccountAccessGapsRegistration
{
    internal static IServiceCollection AddConnectedAccountAccessGaps(this IServiceCollection services)
    {
        services.TryAddSingleton<ConnectedAccountScopes>();
        return services;
    }
}
