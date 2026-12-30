using System.Collections.Concurrent;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>
/// Each owner's connected accounts for one sync kind and when each was last queued. An account is due when it was never
/// queued or was last queued at or before the cutoff. It doesn't model active or reconnect jobs or the cross-owner query;
/// keep that on PostgreSQL.
/// </summary>
public sealed class InMemoryAccountSyncDueConnections : IAccountSyncDueConnections
{
    private readonly ConcurrentDictionary<(JobKind Kind, Guid OwnerId, string Alias), DateTimeOffset?> _accounts = new();
    private readonly ConcurrentDictionary<JobKind, Exception> _failures = new();

    /// <summary>Records an owner's account for <paramref name="kind"/>, and when its last sync was queued, if it was.</summary>
    public void Set(JobKind kind, Guid ownerId, string alias, DateTimeOffset? lastQueuedAt = null) =>
        _accounts[(kind, ownerId, alias)] = lastQueuedAt;

    /// <summary>Makes every listing for <paramref name="kind"/> throw <paramref name="failure"/>.</summary>
    public void Fail(JobKind kind, Exception failure) => _failures[kind] = failure;

    public Task<IReadOnlyList<AccountSyncDue>> ListAsync(JobKind kind, DateTimeOffset dueBefore, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_failures.TryGetValue(kind, out var failure))
            return Task.FromException<IReadOnlyList<AccountSyncDue>>(failure);
        return Task.FromResult<IReadOnlyList<AccountSyncDue>>([.. _accounts
            .Where(account => account.Key.Kind == kind && (account.Value is not { } queued || queued <= dueBefore))
            .Select(account => new AccountSyncDue(account.Key.OwnerId, account.Key.Alias))
            .OrderBy(account => account.OwnerId).ThenBy(account => account.Alias, StringComparer.Ordinal)]);
    }
}
