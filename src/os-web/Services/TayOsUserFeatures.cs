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
            return builder.AddUserDesign().AddUserPageLayouts().AddUserPages();
        }
    }
}

internal sealed class UserAccountLink : IFeatureProvider<IUserFeatureContext>
{
    public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        context.Watch(ChangeTopic.Account());
        context.Watch(IUserProviders.Changed);
        var connections = new AccountConnections(context.Host, context.Services.GetServices<AccountProviderDefinition>(),
            context.Services.GetServices<ILocalAccountSource>());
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
    private IChangeToken? _providerChoices;

    public async Task RefreshAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var choicesChanged = _providerChoices is not { HasChanged: false };
            if (!choicesChanged && _changed is { HasChanged: false } && !_entries.Values.Any(entry => entry.Changed.HasChanged))
                return;

            var changes = user.Changes;
            var changed = changes.Watch(ChangeTopic.Account());
            var providerChoices = changes.Watch(IUserProviders.Changed);
            var grants = await connections.LoadAllAsync(ct);
            var next = await BindEntriesAsync(grants, changed, choicesChanged, ct);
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
            _providerChoices = providerChoices;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, Entry>> BindEntriesAsync(IReadOnlyList<AccountGrant> grants,
        IChangeToken changed, bool choicesChanged, CancellationToken ct)
    {
        var next = new Dictionary<string, Entry>(StringComparer.Ordinal);
        try
        {
            foreach (var grant in grants)
            {
                var alias = grant.ConnectionId;
                if (_entries.TryGetValue(alias, out var existing) && !existing.Changed.HasChanged && existing.Revision == grant.Revision
                    && (!choicesChanged || existing.Account is null && !existing.Disabled
                        || existing.Disabled != await user.Providers.IsEnabledAsync(grant.Provider, ct)))
                {
                    next.Add(alias, existing);
                    continue;
                }

                var accountChanged = user.Changes.Watch(ChangeTopic.Account(alias));
                // The aggregate watch covers aliases that weren't known before the query.
                if (changed.HasChanged)
                    accountChanged = new CompositeChangeToken([accountChanged, changed]);
                // Hosts without readable grants don't need the binder or its OAuth settings.
                var binder = services.GetRequiredService<IConnectedAccountBinder>();
                IConnectedAccount? account = null;
                string? disabledProvider = null;
                try
                {
                    account = await binder.BindAsync(user, grant, accountChanged, ct);
                }
                catch (ProviderDisabledException ex)
                {
                    disabledProvider = ex.ProviderName;
                }
                var unavailable = account is null && grant.LocalProvider is null
                    ? new AccountProviderUnavailable(alias, grant.Provider, grant.DisplayName ?? grant.Provider, grant.Access)
                        { DisabledProviderName = disabledProvider, ResumeRequired = grant.ResumeRequired }
                    : null;
                next.Add(alias, new(grant.Revision, accountChanged, account, unavailable, disabledProvider is not null));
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

    private sealed record Entry(Guid Revision, IChangeToken Changed, IConnectedAccount? Account, AccountProviderUnavailable? Unavailable,
        bool Disabled);
}
