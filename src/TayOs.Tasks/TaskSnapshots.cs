using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Tasks;

internal sealed class TaskSnapshots(TaskStore store, IConnectedAccountRevisions revisions) : ITaskSnapshots
{
    public async Task<IReadOnlyList<TaskSourceSnapshot>> ReadAsync(CancellationToken ct)
    {
        var user = store.User;
        var bound = (await user.ReadAccountsAsync(ct)).ToDictionary(account => account.Alias, StringComparer.Ordinal);
        await using var db = await store.OpenAsync(ct);
        var accounts = await store.ReadableAccounts(db).AsNoTracking().ToListAsync(ct);
        var results = new List<TaskSourceSnapshot>(accounts.Count);
        foreach (var state in accounts.OrderBy(state => state.Alias, StringComparer.Ordinal))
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
                (account, status) = await revisions.BindAsync(user, state.Alias, state.Revision, ct);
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

            var current = store.ReadableAccounts(db);
            var row = await db.Set<TaskSourceRow>().AsNoTracking()
                .Where(row => row.AccountAlias == state.Alias && row.Revision == state.Revision &&
                    current.Any(grant => grant.Alias == row.AccountAlias && grant.Revision == row.Revision))
                .Include(row => row.Lists).ThenInclude(list => list.Items).AsSingleQuery().SingleOrDefaultAsync(ct);
            if (row is null && !await current.AnyAsync(grant => grant.Alias == state.Alias && grant.Revision == state.Revision, ct))
                continue;

            var freshness = row?.Status ?? TaskSourceStatus.NotRefreshed;
            results.Add(new(source, account.DisplayName, TaskStore.CanWrite(state, source) &&
                account.Features.Get<ITaskWriteFeature>() is not null, freshness, row?.LastGoodAt,
                row is null || freshness == TaskSourceStatus.Reconnect ? [] :
                    row.Lists.OrderBy(list => list.ListId, StringComparer.Ordinal).Select(list => list.ToSnapshot()).ToArray())
                { CanArchive = read.CanArchive, CanChangeAccess = account.Features.Get<LocalAccount>() is null });
        }
        return results;
    }
}
