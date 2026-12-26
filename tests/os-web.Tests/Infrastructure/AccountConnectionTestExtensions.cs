using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

internal static class AccountConnectionTestExtensions
{
    public static AccountConnections AccountConnections(this ITayOsUser user)
    {
        var services = ((IServiceScope)user).ServiceProvider;
        return new(user, services.GetServices<AccountProviderDefinition>(), services.GetServices<ILocalAccountSource>());
    }

    public static async Task<string> SaveAsync(this AccountConnections accounts, string provider, ReconnectTarget? target,
        ProviderAccount profile, DelegatedTokens tokens, CancellationToken ct,
        ConnectedAccountAccess access = ConnectedAccountAccess.MailRead) =>
        (await accounts.GetStore(provider).SaveGrantAsync(target, profile, tokens, ct, access)).Outcome;
}

/// <summary>Opens each owner's user once for a test, as a request or job would, and disposes them with the test.</summary>
internal sealed class OpenedUsers(IServiceProvider services) : IAsyncDisposable
{
    private readonly Dictionary<Guid, IOpenTayOsUser> _users = [];

    public async Task<ITayOsUser> OpenAsync(Guid owner)
    {
        if (!_users.TryGetValue(owner, out var user))
            _users[owner] = user = await services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(owner));
        return user;
    }

    /// <summary>Routes account operations to <paramref name="owner"/>'s opened user.</summary>
    public async Task<AccountConnections> AccountsAsync(Guid owner) =>
        new(await OpenAsync(owner), services.GetServices<AccountProviderDefinition>());

    public async ValueTask DisposeAsync()
    {
        foreach (var user in _users.Values)
            await user.DisposeAsync();
    }
}
