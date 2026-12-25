using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class OwnerChanges(TimeProvider time, ILogger<OwnerChanges> logger) : IOwnerChangePublisher
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private readonly Dictionary<(Guid Owner, ChangeTopic Topic), Pending> _pending = new();

    /// <summary>Watches one owner's topic. User code watches through <see cref="IOwnerChanges"/>, which takes the current user.</summary>
    internal IChangeToken Watch(Guid ownerId, ChangeTopic topic)
    {
        var key = (ownerId, topic);
        lock (_pending)
        {
            if (!_pending.TryGetValue(key, out var pending))
            {
                var timer = new CancellationTokenSource(PollInterval, time);
                pending = new Pending(timer);
                _pending.Add(key, pending);
                // The poll and publish paths retire the same generation. Even an abandoned watch expires.
                timer.Token.UnsafeRegister(_ => Expire(key, pending), null);
            }
            return pending.Token;
        }
    }

    public void Publish(Guid ownerId, ChangeTopic topic)
    {
        Pending? exact;
        Pending? broad = null;
        lock (_pending)
        {
            _pending.Remove((ownerId, topic), out exact);
            if (topic.Alias is not null)
            {
                _pending.Remove((ownerId, topic with { Alias = null }), out broad);
            }
        }

        if (exact is not null) Fire(exact);
        if (broad is not null) Fire(broad);
    }

    private void Expire((Guid Owner, ChangeTopic Topic) key, Pending pending)
    {
        lock (_pending)
        {
            if (!_pending.TryGetValue(key, out var current) || current != pending)
            {
                return;
            }
            _pending.Remove(key);
        }
        Fire(pending);
    }

    private void Fire(Pending pending)
    {
        pending.Timer.Dispose();
        try
        {
            pending.Changed.Cancel();
        }
        catch (AggregateException ex)
        {
            // Subscriber failures must not fail a committed write or escape a timer callback.
            logger.LogError(ex, "An owner change callback failed.");
        }
    }

    private sealed class Pending
    {
        public Pending(CancellationTokenSource timer)
        {
            Timer = timer;
            Token = new CancellationChangeToken(Changed.Token);
        }

        public CancellationTokenSource Timer { get; }
        public CancellationTokenSource Changed { get; } = new();
        public IChangeToken Token { get; }
    }
}

/// <summary>Watches the current user's changes.</summary>
internal sealed class CurrentUserChanges(OwnerChanges changes, ICurrentUser currentUser) : IOwnerChanges
{
    public IChangeToken Watch(ChangeTopic topic) => changes.Watch(currentUser.User.Id, topic);
}

/// <summary>Watches one opened user's changes, regardless of the scope that reads it.</summary>
internal sealed class OwnerUserChanges(Guid ownerId, OwnerChanges changes) : IUserChanges
{
    public IChangeToken Watch(ChangeTopic topic) => changes.Watch(ownerId, topic);
}

internal static class OwnerChangeRegistration
{
    public static IServiceCollection AddOwnerChanges(this IServiceCollection services)
    {
        services.TryAddSingleton<OwnerChanges>();
        services.TryAddScoped<IOwnerChanges, CurrentUserChanges>();
        services.TryAddSingleton<IOwnerChangePublisher>(sp => sp.GetRequiredService<OwnerChanges>());
        return services;
    }
}
