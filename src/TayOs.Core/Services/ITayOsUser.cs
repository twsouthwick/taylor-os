using Microsoft.AspNetCore.Http.Features;
using TayOs.Accounts;
using TayOs.Feeds;
using TayOs.Models;

namespace TayOs.Services;

public interface ITayOsUser : IFeatureHost
{
    Guid Id { get; }
}

/// <summary>A user opened by <see cref="TayOsUsers"/>. Disposing it releases the resources its feature hosts registered.</summary>
public interface IOpenTayOsUser : ITayOsUser, IAsyncDisposable;

/// <summary>Opens users explicitly, for code that is handed an owner rather than reading one from its scope.</summary>
public abstract class TayOsUsers
{
    /// <summary>
    /// Builds <paramref name="owner"/>'s user. Its owner-bound data and change features are set before the user feature
    /// chain runs. The caller owns the result and disposes it when the work completes.
    /// </summary>
    public abstract ValueTask<IOpenTayOsUser> OpenAsync(TayOsUser owner, CancellationToken ct = default);
}

/// <summary>Refreshes a scope's connected account entries when their persisted state changes.</summary>
public interface IUserAccountRefresh
{
    Task RefreshAsync(CancellationToken ct);
}

/// <summary>A readable account grant whose provider is unavailable for binding.</summary>
public sealed record AccountProviderUnavailable(string Alias, string ProviderId, string DisplayName, ConnectedAccountAccess Access)
{
    public string? DisabledProviderName { get; init; }
    public bool ResumeRequired { get; init; }
}

/// <summary>
/// The setup a user is built with. Links registered with <c>AddFeatureProvider&lt;IUserFeatureContext, T&gt;</c> run
/// when the user's scope opens and change <c>Host.Features</c>.
/// </summary>
public interface IUserFeatureContext : IFeatureContext<ITayOsUser>
{
    /// <summary>Includes an owner topic in the user's change token without loading the associated features.</summary>
    void Watch(ChangeTopic topic);
}

public static class TayOsUserExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>Watches this user's own change topics, whichever scope reads them.</summary>
        public IUserChanges Changes => user.Features.Get<IUserChanges>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with its change feature.");

        public IReadOnlyList<IConnectedAccount> Accounts => user.Features.GetAll<IConnectedAccount>();

        public IConnectedAccount? Account(string alias) => user.Features.GetKeyed<IConnectedAccount>(alias);

        public bool IsAccountProviderUnavailable(string alias) =>
            user.Features.GetKeyed<AccountProviderUnavailable>(alias) is not null;

        /// <summary>Refreshes invalidated account entries before enumerating them in a long-lived scope.</summary>
        public async Task<IReadOnlyList<IConnectedAccount>> ReadAccountsAsync(CancellationToken ct)
        {
            if (user.Features.Get<IUserAccountRefresh>() is { } refresh)
                await refresh.RefreshAsync(ct);
            return user.Accounts;
        }

        /// <summary>Refreshes invalidated account entries before looking up an alias in a long-lived scope.</summary>
        public async Task<IConnectedAccount?> ReadAccountAsync(string alias, CancellationToken ct)
        {
            if (user.Features.Get<IUserAccountRefresh>() is { } refresh)
                await refresh.RefreshAsync(ct);
            return user.Account(alias);
        }
    }
}
