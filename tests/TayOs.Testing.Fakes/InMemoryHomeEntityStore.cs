using TayOs.Home;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's Home allowlist and latest states. <see cref="Connect"/> stands in for an account with Home read access;
/// writes to an account that isn't connected, or with a changed revision, save nothing. Refresh writes from a job in
/// <see cref="LostLeases"/> save nothing either.
/// </summary>
public sealed class InMemoryHomeEntityStore : IHomeEntityStore
{
    private readonly Dictionary<string, HomeAccount> _accounts = new(StringComparer.Ordinal);
    private readonly List<HomeEntity> _entities = [];

    public IReadOnlyList<HomeEntity> Entities => _entities;

    /// <summary>Jobs whose attempts no longer hold their lease.</summary>
    public HashSet<Guid> LostLeases { get; } = [];

    /// <summary>Runs before an add is saved, as a reconnect that races the add does.</summary>
    public Action? BeforeAdd { get; set; }

    public HomeAccount Connect(string alias, string? displayName = null)
    {
        var account = new HomeAccount(alias, displayName ?? alias, Guid.NewGuid());
        _accounts[alias] = account;
        return account;
    }

    public void Disconnect(string alias) => _accounts.Remove(alias);

    public HomeEntity? Find(string alias, string entityId) =>
        _entities.SingleOrDefault(entity => entity.AccountAlias == alias && entity.EntityId == entityId);

    public Task<IReadOnlyList<HomeAccount>> ReadAccountsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HomeAccount>>([.. _accounts.Values.OrderBy(account => account.DisplayName, StringComparer.CurrentCulture)]);

    public Task<IReadOnlyList<HomeEntity>> ReadEntitiesAsync(string? alias, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HomeEntity>>([.. _entities.Where(entity => _accounts.ContainsKey(entity.AccountAlias)
            && (alias is null || entity.AccountAlias == alias))]);

    public Task<HomeAddResult> AddAsync(string alias, Guid revision, HomeEntityInfo entity, string? room, int limit, CancellationToken ct)
    {
        BeforeAdd?.Invoke();
        if (!_accounts.TryGetValue(alias, out var account))
            return Task.FromResult(HomeAddResult.AccessLost);
        if (account.Revision != revision)
            return Task.FromResult(HomeAddResult.ConnectionChanged);
        if (Find(alias, entity.EntityId) is not null)
            return Task.FromResult(HomeAddResult.AlreadyAdded);
        if (_entities.Count(saved => saved.AccountAlias == alias) >= limit)
            return Task.FromResult(HomeAddResult.LimitReached);
        _entities.Add(new(alias, entity.EntityId, entity.Name, entity.Domain, room, entity.Sensitivity, null));
        return Task.FromResult(HomeAddResult.Added);
    }

    public Task<bool> RemoveAsync(string alias, string entityId, CancellationToken ct) =>
        Task.FromResult(_accounts.ContainsKey(alias) && Find(alias, entityId) is { } entity && _entities.Remove(entity));

    public Task<bool> SetRoomAsync(string alias, string entityId, string? room, CancellationToken ct) =>
        Task.FromResult(Replace(alias, entityId, entity => entity with { Room = room }));

    public Task<HomeRecordResult> RecordStatesAsync(string alias, Guid revision, HomeJobFence fence,
        IReadOnlyList<HomeStateRecord> states, CancellationToken ct)
    {
        if (Check(alias, revision, fence) is var result and not HomeRecordResult.Saved)
            return Task.FromResult(result);
        foreach (var state in states)
            Replace(alias, state.EntityId, entity => entity with
            {
                State = new(state.Reading.Kind, state.Reading.Value, state.Reading.Unit, state.Reading.LastChanged, state.ReadAt,
                    HomeSourceStatus.Fresh)
            });
        return Task.FromResult(HomeRecordResult.Saved);
    }

    public Task<HomeRecordResult> MarkStatusAsync(string alias, Guid revision, HomeJobFence fence, HomeSourceStatus status,
        CancellationToken ct)
    {
        if (Check(alias, revision, fence) is var result and not HomeRecordResult.Saved)
            return Task.FromResult(result);
        foreach (var entity in _entities.Where(entity => entity.AccountAlias == alias && entity.State is not null).ToArray())
            Replace(alias, entity.EntityId, saved => saved with { State = saved.State! with { Status = status } });
        return Task.FromResult(HomeRecordResult.Saved);
    }

    public Task<HomeRecordResult> RecordAreasAsync(string alias, Guid revision, HomeJobFence fence,
        IReadOnlyDictionary<string, string?>? areas, DateTimeOffset checkedAt, CancellationToken ct)
    {
        if (Check(alias, revision, fence) is var result and not HomeRecordResult.Saved)
            return Task.FromResult(result);
        if (areas is null)
            MarkAreas(alias, checkedAt);
        else
            foreach (var (entityId, area) in areas)
                Replace(alias, entityId, entity => entity with { Area = area, AreaCheckedAt = checkedAt });
        return Task.FromResult(HomeRecordResult.Saved);
    }

    public Task RequestAreaCheckAsync(string alias, CancellationToken ct)
    {
        MarkAreas(alias, null);
        return Task.CompletedTask;
    }

    private void MarkAreas(string alias, DateTimeOffset? checkedAt)
    {
        for (var i = 0; i < _entities.Count; i++)
            if (_entities[i].AccountAlias == alias)
                _entities[i] = _entities[i] with { AreaCheckedAt = checkedAt };
    }

    private HomeRecordResult Check(string alias, Guid revision, HomeJobFence fence) =>
        LostLeases.Contains(fence.JobId) ? HomeRecordResult.LeaseLost
        : _accounts.TryGetValue(alias, out var account) && account.Revision == revision ? HomeRecordResult.Saved
        : HomeRecordResult.SourceChanged;

    private bool Replace(string alias, string entityId, Func<HomeEntity, HomeEntity> change)
    {
        var index = _entities.FindIndex(entity => entity.AccountAlias == alias && entity.EntityId == entityId);
        if (!_accounts.ContainsKey(alias) || index < 0)
            return false;
        _entities[index] = change(_entities[index]);
        return true;
    }
}
