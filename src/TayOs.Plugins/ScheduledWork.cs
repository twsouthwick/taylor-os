namespace TayOs.Services;

/// <summary>
/// Work that a background schedule runs on each tick. The hosted loop owns the timer, shutdown and retries after transient
/// failures; <see cref="RunOnceAsync"/> runs a single tick, so tests can drive the work without starting the loop.
/// </summary>
public interface IScheduledWork
{
    /// <summary>Runs one tick of the schedule.</summary>
    Task RunOnceAsync(CancellationToken ct);
}
