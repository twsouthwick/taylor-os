using System.Collections.Concurrent;
using TayOs.Services.News;

namespace TayOs.Testing.Fakes;

/// <summary>
/// Owners with News sources and when each last refreshed. An owner is due when it has never refreshed or last refreshed
/// at or before the cutoff. It doesn't model sources, queued jobs or the cross-owner query; keep that on PostgreSQL.
/// </summary>
public sealed class InMemoryNewsRefreshDueOwners : INewsRefreshDueOwners
{
    private readonly ConcurrentDictionary<Guid, DateTimeOffset?> _owners = new();

    /// <summary>Records an owner that follows News sources, and when its last News refresh finished, if it has.</summary>
    public void Set(Guid ownerId, DateTimeOffset? lastRefreshedAt = null) => _owners[ownerId] = lastRefreshedAt;

    public Task<IReadOnlyList<Guid>> ListAsync(DateTimeOffset dueBefore, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<Guid>>([.. _owners
            .Where(owner => owner.Value is not { } refreshed || refreshed <= dueBefore)
            .Select(owner => owner.Key)
            .Order()]);
    }
}
