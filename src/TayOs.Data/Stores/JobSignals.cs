using System.Collections.Concurrent;
using System.Threading.Channels;

namespace TayOs.Services;

internal sealed class JobSignal
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(1);

    public void Pulse() => _channel.Writer.TryWrite(true);

    public async Task WaitAsync(TimeSpan pollInterval, TimeProvider time, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(pollInterval, time);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await _channel.Reader.ReadAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // PostgreSQL may have changed without a local signal.
        }
    }
}

internal sealed class JobSignals
{
    private readonly ConcurrentDictionary<Subscription, byte> _subscriptions = new();

    public JobSignal Worker { get; } = new();
    public JobSignal InboxSchedule { get; } = new();

    public Subscription Subscribe(Guid ownerId)
    {
        var subscription = new Subscription(this, ownerId);
        _subscriptions.TryAdd(subscription, 0);
        return subscription;
    }

    public void Publish(Guid ownerId, bool wakeWorker = false)
    {
        foreach (var subscription in _subscriptions)
        {
            if (subscription.Key.OwnerId == ownerId)
            {
                subscription.Key.Signal.Pulse();
            }
        }

        if (wakeWorker)
        {
            Worker.Pulse();
        }
    }

    internal sealed class Subscription(JobSignals signals, Guid ownerId) : IDisposable
    {
        public Guid OwnerId { get; } = ownerId;
        public JobSignal Signal { get; } = new();

        public void Dispose() => signals._subscriptions.TryRemove(this, out _);
    }
}
