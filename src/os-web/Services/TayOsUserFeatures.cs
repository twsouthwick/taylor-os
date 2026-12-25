using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Services;

internal static class TayOsUserFeatures
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Builds each user scope's, request's and circuit's <see cref="ITayOsUser"/> through the
        /// <see cref="IUserFeatureContext"/> chain when the scope binds its owner.
        /// </summary>
        public ITayOsBuilder AddUserFeatures()
        {
            builder.Builder.Services.AddTayOsUserHost();
            return builder;
        }
    }
}

internal sealed class UserAccountLink : IFeatureProvider<IUserFeatureContext>
{
    public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        context.Watch(ChangeTopic.Account());
        var connections = new AccountConnections(context.Host, context.Services.GetServices<AccountProviderDefinition>());
        if (connections.HasProviders)
        {
            var entries = new UserAccountEntries(context.Host, connections, context.Services);
            await entries.RefreshAsync(ct);
            context.Host.Features.Set<IUserAccountRefresh>(entries);
        }
        await next();
    }
}

/// <summary>Reconciles persisted accounts on demand without rerunning the user chain or replacing unchanged entries.</summary>
internal sealed class UserAccountEntries(ITayOsUser user, AccountConnections connections, IServiceProvider services)
    : IUserAccountRefresh
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private IChangeToken? _changed;

    public async Task RefreshAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_changed is { HasChanged: false } && !_entries.Values.Any(entry => entry.Changed.HasChanged))
                return;

            var changes = services.GetRequiredService<IOwnerChanges>();
            var changed = changes.Watch(ChangeTopic.Account());
            var grants = await connections.LoadAllAsync(ct);
            var next = await BindEntriesAsync(grants, changed, changes, ct);
            foreach (var (alias, entry) in _entries)
            {
                if (next.ContainsKey(alias))
                    continue;
                if (ReferenceEquals(user.Account(alias), entry.Account))
                    await user.Features.RemoveKeyedAsync<IConnectedAccount>(alias);
                user.Features.RemoveKeyed<AccountProviderUnavailable>(alias);
            }
            foreach (var (alias, entry) in next)
            {
                _entries.TryGetValue(alias, out var previous);
                if (ReferenceEquals(entry, previous))
                    continue;

                var current = user.Account(alias);
                if (ReferenceEquals(current, previous?.Account))
                {
                    // Other user links may replace or remove our entry. Leave their choice in place.
                    if (entry.Account is { } account)
                        await user.Features.SetKeyedAsync(alias, account);
                    else if (current is not null)
                        await user.Features.RemoveKeyedAsync<IConnectedAccount>(alias);
                }
                else if (entry.Account is { } unused)
                {
                    await FeatureHostLifetime.ReleaseAsync(unused);
                }

                if (entry.Unavailable is { } unavailable)
                    user.Features.SetKeyed(alias, unavailable);
                else
                    user.Features.RemoveKeyed<AccountProviderUnavailable>(alias);
            }

            _entries = next;
            _changed = changed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, Entry>> BindEntriesAsync(IReadOnlyList<AccountGrant> grants,
        IChangeToken changed, IOwnerChanges changes, CancellationToken ct)
    {
        var next = new Dictionary<string, Entry>(StringComparer.Ordinal);
        try
        {
            foreach (var grant in grants)
            {
                var alias = grant.ConnectionId;
                if (_entries.TryGetValue(alias, out var existing) && !existing.Changed.HasChanged && existing.Revision == grant.Revision)
                {
                    next.Add(alias, existing);
                    continue;
                }

                var accountChanged = changes.Watch(ChangeTopic.Account(alias));
                // The aggregate watch covers aliases that weren't known before the query.
                if (changed.HasChanged)
                    accountChanged = new CompositeChangeToken([accountChanged, changed]);
                // Hosts without readable grants don't need the binder or its OAuth settings.
                var binder = services.GetRequiredService<IConnectedAccountBinder>();
                var account = await binder.BindAsync(user, grant, accountChanged, ct);
                var unavailable = account is null
                    ? new AccountProviderUnavailable(alias, grant.Provider, grant.DisplayName ?? grant.Provider, grant.Access)
                    : null;
                next.Add(alias, new(grant.Revision, accountChanged, account, unavailable));
            }

            return next;
        }
        catch
        {
            foreach (var (alias, entry) in next)
            {
                _entries.TryGetValue(alias, out var previous);
                if (!ReferenceEquals(entry, previous) && entry.Account is { } account)
                    await FeatureHostLifetime.ReleaseAsync(account);
            }
            throw;
        }
    }

    private sealed record Entry(Guid Revision, IChangeToken Changed, IConnectedAccount? Account, AccountProviderUnavailable? Unavailable);
}
