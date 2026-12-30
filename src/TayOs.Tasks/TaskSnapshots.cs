using Microsoft.Extensions.Options;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Tasks;

internal sealed class TaskSnapshots(ITayOsUser user, ITaskMutationStore store,
    IOptions<ConnectedAccountScopeOptions> accessOptions) : ITaskSnapshots
{
    private readonly HashSet<string> _taskWriteProviders = accessOptions.Value.Requests
        .Where(request => request.Access == ConnectedAccountAccess.TasksWrite && request.Features.Contains(typeof(ITaskWriteFeature)))
        .Select(request => request.Provider).ToHashSet(StringComparer.Ordinal);

    public async Task<IReadOnlyList<TaskSourceSnapshot>> ReadAsync(CancellationToken ct)
    {
        var bound = (await user.ReadAccountsAsync(ct)).ToDictionary(account => account.Alias, StringComparer.Ordinal);
        var accounts = await store.ReadAccountsAsync(ct);
        var results = new List<TaskSourceSnapshot>(accounts.Count);
        foreach (var state in accounts)
        {
            var source = new TaskSourceKey(user.Id, state.Alias, state.Revision);
            if (!bound.ContainsKey(state.Alias) && user.IsAccountProviderUnavailable(state.Alias))
            {
                results.Add(new(source, state.DisplayName, false, TaskSourceStatus.Unavailable, null, []));
                continue;
            }

            // Bind the same revision as the query, not whichever revision happened to be in the circuit.
            IConnectedAccount? account;
            AccountGrantBindingStatus status;
            try
            {
                (account, status) = await user.BindAccountAsync(state.Alias, state.Revision, ct);
            }
            catch (ProviderDisabledException)
            {
                results.Add(new(source, state.DisplayName, false, TaskSourceStatus.Unavailable, null, []));
                continue;
            }
            if (status == AccountGrantBindingStatus.ProviderUnavailable)
                results.Add(new(source, state.DisplayName, false, TaskSourceStatus.Unavailable, null, []));
            if (account?.Alias != state.Alias || account.Features.Get<ITaskReadFeature>() is not { } read)
                continue;

            if (await store.ReadSourceAsync(state.Alias, state.Revision, ct) is not { } saved)
                continue;
            var supportsWrites = _taskWriteProviders.Contains(account.Provider.Id);
            results.Add(new(source, account.DisplayName, supportsWrites && state.HasWriteGrant &&
                account.Features.Get<ITaskWriteFeature>() is not null, saved.Status, saved.LastGoodAt,
                saved.Status == TaskSourceStatus.Reconnect ? [] : saved.Lists)
                {
                    CanArchive = read.CanArchive,
                    CanChangeAccess = supportsWrites && account.Features.Get<LocalAccount>() is null,
                    IsReadOnlySource = !supportsWrites
                });
        }
        return results;
    }
}
