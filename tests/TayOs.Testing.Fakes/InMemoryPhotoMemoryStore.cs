using TayOs.Photos;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's saved memories. <see cref="Connect"/> stands in for an account with Photos read access; connecting it again
/// gives it a new revision, which hides memories synced under the old one. Writes to an account that isn't connected, with a changed
/// revision, or from a job in <see cref="LostLeases"/> save nothing.
/// </summary>
public sealed class InMemoryPhotoMemoryStore : IPhotoMemoryStore
{
    private readonly Dictionary<string, PhotoMemoryAccount> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Guid Revision, PhotoMemorySource Source)> _sources = new(StringComparer.Ordinal);

    /// <summary>Jobs whose attempts no longer hold their lease.</summary>
    public HashSet<Guid> LostLeases { get; } = [];

    public PhotoMemoryAccount Connect(string alias)
    {
        // Connecting again bumps the cache generation, as a reconnect does.
        var account = new PhotoMemoryAccount(alias, Guid.NewGuid(),
            _accounts.TryGetValue(alias, out var previous) ? previous.CacheGeneration + 1 : 1);
        _accounts[alias] = account;
        return account;
    }

    public void Disconnect(string alias) => _accounts.Remove(alias);

    /// <summary>Saves <paramref name="memories"/> as if a sync for <paramref name="date"/> had already run.</summary>
    public void Seed(string alias, DateOnly date, params PhotoMemory[] memories) =>
        _sources[alias] = (_accounts[alias].Revision, new(alias, date, DateTimeOffset.UnixEpoch, date, DateTimeOffset.UnixEpoch, PhotoMemoryStatus.Fresh, memories));

    public PhotoMemorySource? Find(string alias) =>
        _sources.TryGetValue(alias, out var saved) && _accounts.TryGetValue(alias, out var account) && account.Revision == saved.Revision
            ? saved.Source
            : null;

    public Task<IReadOnlyList<PhotoMemoryAccount>> ReadAccountsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PhotoMemoryAccount>>([.. _accounts.Values.OrderBy(account => account.Alias, StringComparer.Ordinal)]);

    public Task<IReadOnlyList<PhotoMemorySource>> ReadSourcesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PhotoMemorySource>>([.. _accounts.Keys.Order(StringComparer.Ordinal).Select(Find)
            .OfType<PhotoMemorySource>()]);

    public Task<PhotoRecordResult> RecordMemoriesAsync(string alias, Guid revision, PhotoJobFence fence, DateOnly date,
        DateTimeOffset syncedAt, IReadOnlyList<PhotoMemory> memories, CancellationToken ct)
    {
        if (Check(alias, revision, fence) is var result and not PhotoRecordResult.Saved)
            return Task.FromResult(result);
        _sources[alias] = (revision, new(alias, date, syncedAt, date, syncedAt, PhotoMemoryStatus.Fresh, [.. memories]));
        return Task.FromResult(PhotoRecordResult.Saved);
    }

    public Task<PhotoRecordResult> MarkStatusAsync(string alias, Guid revision, PhotoJobFence fence, DateOnly date,
        DateTimeOffset attemptedAt, PhotoMemoryStatus status, CancellationToken ct)
    {
        if (Check(alias, revision, fence) is var result and not PhotoRecordResult.Saved)
            return Task.FromResult(result);
        _sources[alias] = _sources.TryGetValue(alias, out var saved) && saved.Revision == revision
            ? saved with { Source = saved.Source with { AttemptedFor = date, AttemptedAt = attemptedAt, Status = status } }
            : (revision, new(alias, date, attemptedAt, null, null, status, []));
        return Task.FromResult(PhotoRecordResult.Saved);
    }

    private PhotoRecordResult Check(string alias, Guid revision, PhotoJobFence fence) =>
        LostLeases.Contains(fence.JobId) ? PhotoRecordResult.LeaseLost
        : _accounts.TryGetValue(alias, out var account) && account.Revision == revision ? PhotoRecordResult.Saved
        : PhotoRecordResult.SourceChanged;
}
