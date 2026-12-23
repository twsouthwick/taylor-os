namespace TayOs.Data;

/// <summary>Locks a row in the current owner's transaction and returns it tracked, including its concurrency tokens.</summary>
public interface IOwnedRowLockStore
{
    /// <summary>Finds the row by its primary key, excluding the owner key, which comes from the context.</summary>
    Task<TEntity?> FindForUpdateAsync<TEntity, TKey>(TayOsDbContextBase db, TKey id, CancellationToken ct)
        where TEntity : class, IOwnedEntity;
}

/// <summary>Database-specific Copilot session operations that share the caller's transaction.</summary>
public interface ICopilotSessionDatabaseOperations
{
    Task<bool> LockRunningAsync(TayOsDbContextBase db, Guid ownerId, Guid sessionId, CancellationToken ct);
    Task EndAttemptAsync(TayOsDbContextBase db, Guid ownerId, Guid jobId, int attempt, string status, CancellationToken ct);
}
