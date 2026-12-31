using TayOs.Models;

namespace TayOs.Services;

/// <summary>An owner's connected account that is due a scheduled sync.</summary>
public sealed record AccountSyncDue(Guid OwnerId, string Alias);

/// <summary>Lists every owner's connected accounts that are due a scheduled account sync.</summary>
public interface IAccountSyncDueConnections
{
    /// <summary>
    /// Every owner's connections that are due a <paramref name="kind"/> job: none is queued or running, none was queued
    /// after <paramref name="dueBefore"/>, the provider has not paused syncs for that connection, and the latest didn't end
    /// asking for a reconnect. The caller still checks that each account has the schedule's feature, in its owner's scope.
    /// </summary>
    Task<IReadOnlyList<AccountSyncDue>> ListAsync(JobKind kind, DateTimeOffset dueBefore, CancellationToken ct);
}
