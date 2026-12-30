using TayOs.Tasks;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's Tasks connections, saved sources and queued writes. Connections are added by the test; a fence holds its
/// lease until <see cref="LoseLease"/> is called for its job. A single lock stands in for the owner lock, and it models no
/// transactions; keep PostgreSQL tests for those. Like a database call, each store call throws once its token is cancelled.
/// </summary>
public sealed class InMemoryTaskMutationStore(Guid ownerId) : ITaskMutationStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Account> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Source> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, TaskWriteRequest> _queued = [];
    private readonly HashSet<Guid> _lostLeases = [];
    private int _holds;

    public Guid OwnerId => ownerId;

    /// <summary>The number of write holds not yet released.</summary>
    public int OpenHolds => Volatile.Read(ref _holds);

    /// <summary>When set, the next receipt fails to save, as a database failure after the provider answered does.</summary>
    public bool FailNextReceipt { get; set; }

    /// <summary>Adds a connection with Tasks read access, and write access when <paramref name="write"/> is set.</summary>
    public TaskSourceKey Connect(string alias, string displayName, bool write)
    {
        lock (_gate)
        {
            _accounts[alias] = new(displayName, Guid.NewGuid(), write);
            return new(ownerId, alias, _accounts[alias].Revision);
        }
    }

    /// <summary>Replaces the connection's grant with a new revision and clears its saved source, as reconnecting does.</summary>
    public TaskSourceKey Reconnect(string alias, bool write)
    {
        lock (_gate)
        {
            var account = _accounts[alias];
            _sources.Remove(alias);
            _accounts[alias] = account with { Revision = Guid.NewGuid(), Write = write };
            return new(ownerId, alias, _accounts[alias].Revision);
        }
    }

    /// <summary>Removes the connection and its saved source, as a disconnect does.</summary>
    public bool Disconnect(string alias)
    {
        lock (_gate)
        {
            _sources.Remove(alias);
            return _accounts.Remove(alias);
        }
    }

    /// <summary>Saves a change as the protected input of the owner's queued write job.</summary>
    public void Queue(Guid jobId, TaskWriteRequest request)
    {
        lock (_gate)
            _queued[jobId] = request;
    }

    /// <summary>Makes the job's attempt lose its lease, as a cancellation or a newer claim does.</summary>
    public void LoseLease(Guid jobId)
    {
        lock (_gate)
            _lostLeases.Add(jobId);
    }

    public Task<IReadOnlyList<TaskAccount>> ReadAccountsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<TaskAccount>>([.. _accounts.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => new TaskAccount(entry.Key, entry.Value.DisplayName, entry.Value.Revision, entry.Value.Write))]);
    }

    public Task<TaskStoredSource?> ReadSourceAsync(string alias, Guid revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_accounts.TryGetValue(alias, out var account) || account.Revision != revision)
                return Task.FromResult<TaskStoredSource?>(null);
            if (!_sources.TryGetValue(alias, out var source) || source.State.Revision != revision)
                return Task.FromResult<TaskStoredSource?>(new(TaskSourceStatus.NotRefreshed, null, []));
            return Task.FromResult<TaskStoredSource?>(new(source.State.Status, source.State.LastGoodAt,
                [.. source.Lists.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => entry.Value.Snapshot())]));
        }
    }

    public Task<TaskWriteTarget> ReadWriteTargetAsync(TaskSourceKey source, TaskListKey list, string? taskId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _sources.TryGetValue(source.AccountAlias, out var saved);
            List? savedList = null;
            var listExists = list.AccountAlias == source.AccountAlias && saved?.Lists.TryGetValue(list.ListId, out savedList) == true;
            var item = taskId is not null && savedList?.Items.TryGetValue(taskId, out var found) == true ? found : null;
            return Task.FromResult(new TaskWriteTarget(CanWrite(source), saved?.State, listExists, item));
        }
    }

    public Task<TaskWriteRequest?> ReadQueuedWriteAsync(Guid jobId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(_queued.GetValueOrDefault(jobId));
    }

    public Task<TaskRefreshStart> BeginRefreshAsync(string alias, TaskJobFence fence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_accounts.TryGetValue(alias, out var account))
                return Task.FromResult(new TaskRefreshStart(TaskFenceResult.AccessLost, default, null));
            _sources.TryGetValue(alias, out var source);
            if (source?.State is { Status: TaskSourceStatus.OutcomeUnconfirmed } state && state.Revision == account.Revision)
            {
                if (!HoldsLease(fence))
                    return Task.FromResult(new TaskRefreshStart(TaskFenceResult.LeaseLost, account.Revision, null));
                source.State = state with { Generation = Guid.NewGuid() };
            }
            return Task.FromResult(new TaskRefreshStart(TaskFenceResult.Saved, account.Revision, source?.State));
        }
    }

    public Task<TaskFenceResult> RecordRefreshAsync(TaskSourceKey source, Guid? generation, TaskRefreshRecord record, TaskJobFence fence,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!HoldsLease(fence))
                return Task.FromResult(TaskFenceResult.LeaseLost);
            if (!_accounts.TryGetValue(source.AccountAlias, out var account))
                return Task.FromResult(TaskFenceResult.AccessLost);
            _sources.TryGetValue(source.AccountAlias, out var saved);
            if (account.Revision != source.Revision || saved?.State.Generation != generation)
                return Task.FromResult(TaskFenceResult.SourceChanged);
            saved = ResetGrant(saved, source);
            if (record.Lists is { } lists)
            {
                saved.Lists.Clear();
                foreach (var list in lists)
                    saved.Lists[list.List.Key.ListId] = new(list.List,
                        list.Items.ToDictionary(item => item.Key.TaskId, StringComparer.Ordinal));
                saved.State = saved.State with { LastGoodAt = record.RefreshedAt };
            }
            saved.State = saved.State with { Status = record.Status, Generation = Guid.NewGuid() };
            return Task.FromResult(TaskFenceResult.Saved);
        }
    }

    public Task<bool> MarkReconnectAsync(TaskSourceKey source, Guid? generation)
    {
        lock (_gate)
        {
            _sources.TryGetValue(source.AccountAlias, out var saved);
            if (source.OwnerId != ownerId || saved?.State.Generation != generation ||
                !_accounts.TryGetValue(source.AccountAlias, out var account) || account.Revision != source.Revision)
                return Task.FromResult(false);
            saved = ResetGrant(saved, source);
            saved.State = saved.State with { Status = TaskSourceStatus.Reconnect, Generation = Guid.NewGuid() };
            return Task.FromResult(true);
        }
    }

    public Task<TaskFenceResult> CheckpointAsync(TaskSourceKey source, Guid generation, Guid attempt, TaskJobFence? fence,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!CanWrite(source))
                return Task.FromResult(TaskFenceResult.AccessLost);
            if (!_sources.TryGetValue(source.AccountAlias, out var saved) || saved.State.Generation != generation ||
                saved.State.Revision != source.Revision)
                return Task.FromResult(TaskFenceResult.SourceChanged);
            if (fence is { } checkedFence && !HoldsLease(checkedFence))
                return Task.FromResult(TaskFenceResult.LeaseLost);
            saved.State = saved.State with { Status = TaskSourceStatus.OutcomeUnconfirmed, Generation = attempt };
            return Task.FromResult(TaskFenceResult.Saved);
        }
    }

    public Task<ITaskWriteHold> HoldSendAsync(TaskSourceKey source, Guid attempt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _sources.TryGetValue(source.AccountAlias, out var saved);
            var result = saved?.State.Generation != attempt ? TaskFenceResult.SourceChanged
                : !CanWrite(source) ? TaskFenceResult.AccessLost
                : TaskFenceResult.Saved;
            Interlocked.Increment(ref _holds);
            return Task.FromResult<ITaskWriteHold>(new Hold(this, source.AccountAlias, result));
        }
    }

    public Task<bool> ReplaceListAsync(TaskSourceKey source, TaskListKey list, IReadOnlyList<TaskItem> items, Guid receipt,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_sources.TryGetValue(source.AccountAlias, out var saved) || saved.State.Generation != receipt ||
                !_accounts.TryGetValue(source.AccountAlias, out var account) || account.Revision != source.Revision)
                return Task.FromResult(false);
            var info = saved.Lists.TryGetValue(list.ListId, out var existing) ? existing.Info : new(list, list.ListId);
            saved.Lists[list.ListId] = new(info, items.ToDictionary(item => item.Key.TaskId, StringComparer.Ordinal));
            saved.State = saved.State with { Status = TaskSourceStatus.Fresh, Generation = Guid.NewGuid() };
            return Task.FromResult(true);
        }
    }

    private bool CanWrite(TaskSourceKey source) =>
        _accounts.TryGetValue(source.AccountAlias, out var account) && account.Revision == source.Revision && account.Write;

    private bool HoldsLease(TaskJobFence fence) => fence.OwnerId == ownerId && !_lostLeases.Contains(fence.JobId);

    private Source ResetGrant(Source? saved, TaskSourceKey source)
    {
        if (saved is null)
        {
            saved = new(new(source.Revision, Guid.Empty, TaskSourceStatus.NotRefreshed, null));
            _sources[source.AccountAlias] = saved;
        }
        else if (saved.State.Revision != source.Revision)
        {
            saved.Lists.Clear();
            saved.State = new(source.Revision, saved.State.Generation, TaskSourceStatus.NotRefreshed, null);
        }
        return saved;
    }

    private sealed record Account(string DisplayName, Guid Revision, bool Write);

    private sealed class Source(TaskSourceState state)
    {
        public TaskSourceState State { get; set; } = state;
        public Dictionary<string, List> Lists { get; } = new(StringComparer.Ordinal);
    }

    private sealed record List(TaskListInfo Info, Dictionary<string, TaskItem> Items)
    {
        public TaskListSnapshot Snapshot() => new(Info, [.. Items.Values]);
    }

    private sealed class Hold(InMemoryTaskMutationStore store, string alias, TaskFenceResult result) : ITaskWriteHold
    {
        private int _released;

        public TaskFenceResult Result => result;

        public Task<bool> HoldsLeaseAsync(TaskJobFence fence, CancellationToken ct)
        {
            lock (store._gate)
                return Task.FromResult(store.HoldsLease(fence));
        }

        public Task<bool> SaveReceiptAsync(TaskWriteReceipt receipt, CancellationToken ct)
        {
            if (result == TaskFenceResult.SourceChanged)
                throw new InvalidOperationException("The write's marker changed, so it has no receipt to save.");
            lock (store._gate)
            {
                if (store.FailNextReceipt)
                {
                    store.FailNextReceipt = false;
                    return Task.FromResult(false);
                }
                var saved = store._sources[alias];
                saved.State = saved.State with { Status = receipt.Status, Generation = receipt.Generation };
                if (receipt.Confirmed is { } confirmed && saved.Lists.TryGetValue(confirmed.Key.List.ListId, out var list))
                    list.Items[confirmed.Key.TaskId] = confirmed;
                return Task.FromResult(true);
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                Interlocked.Decrement(ref store._holds);
            return ValueTask.CompletedTask;
        }
    }
}
