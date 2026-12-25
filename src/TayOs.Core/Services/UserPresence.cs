namespace TayOs.Services;

/// <summary>
/// Rereads whether the owner has data a module contributes as a <typeparamref name="TMarker"/> user feature. The marker is
/// set on <see cref="IFeatureHost.Features"/> only while the owner has it, and is first read on refresh.
/// </summary>
public interface IUserPresence<TMarker> where TMarker : class
{
    Task RefreshAsync(CancellationToken ct);
}

/// <summary>The owner has queued, running or retained jobs.</summary>
public sealed class OwnerJobs
{
    public static OwnerJobs Instance { get; } = new();
    private OwnerJobs() { }
}

/// <summary>The owner has agent runs, private agent definitions or agent schedules.</summary>
public sealed class OwnerAgentWork
{
    public static OwnerAgentWork Instance { get; } = new();
    private OwnerAgentWork() { }
}

/// <summary>The owner has running or retained Copilot sessions.</summary>
public sealed class OwnerCopilotSessions
{
    public static OwnerCopilotSessions Instance { get; } = new();
    private OwnerCopilotSessions() { }
}

public static class UserPresenceExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>Rereads <typeparamref name="TMarker"/> if its owner topics changed since the last read.</summary>
        public Task ReadPresenceAsync<TMarker>(CancellationToken ct) where TMarker : class =>
            user.Features.Get<IUserPresence<TMarker>>()?.RefreshAsync(ct) ?? Task.CompletedTask;
    }
}
