using TayOs.Feeds;

namespace TayOs.Data;

public interface IDbFeedStateUpdate : IFeedStateUpdate
{
    /// <summary>
    /// Stages provider state on the supplied user context without saving it. An incomplete reconciliation must
    /// discard any cached state that could prevent a complete read on the next refresh.
    /// </summary>
    Task ApplyAsync(TayOsDbContextBase db, bool complete, CancellationToken ct);
}

public static class FeedStatePersistence
{
    public static Task ApplyFeedStateAsync(this TayOsDbContextBase db, IFeedStateUpdate? update, bool complete, CancellationToken ct) =>
        update switch
        {
            null => Task.CompletedTask,
            IDbFeedStateUpdate pending => pending.ApplyAsync(db, complete, ct),
            _ => throw new InvalidOperationException("The feed provider's state update cannot be applied to the database.")
        };
}

/// <summary>
/// Removes a feed provider's saved state for sources the owner no longer follows. The News module calls it on the
/// owner's context, in the transaction that removes the sources. Register with <c>TryAddEnumerable</c>.
/// </summary>
public interface IDbFeedStateCleanup
{
    Task RemoveAsync(TayOsDbContextBase db, IReadOnlyCollection<Guid> sourceIds, CancellationToken ct);
}
