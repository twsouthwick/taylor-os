using Microsoft.Extensions.Time.Testing;
using TayOs.Services;
using Xunit;

namespace TayOs.Data.Tests;

[Trait("Category", "Unit")]
public sealed class JobSignalsTests
{
    [Fact]
    public async Task TimeoutDoesNotConsumeTheNextPulse()
    {
        var time = new FakeTimeProvider();
        var signal = new JobSignal();
        var interval = TimeSpan.FromSeconds(5);
        var wait = signal.WaitAsync(interval, time, default);
        time.Advance(interval - TimeSpan.FromMilliseconds(1));
        Assert.False(wait.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));
        await wait.WaitAsync(TimeSpan.FromSeconds(5));

        signal.Pulse();
        Assert.True(signal.WaitAsync(interval, time, default).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task CancellingAWaitDoesNotConsumeTheNextPulse()
    {
        var time = new FakeTimeProvider();
        var signal = new JobSignal();
        using var cancellation = new CancellationTokenSource();
        var wait = signal.WaitAsync(TimeSpan.FromSeconds(5), time, cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);

        signal.Pulse();
        Assert.True(signal.WaitAsync(TimeSpan.FromSeconds(5), time, default).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task PublishingWakesOnlySubscriptionsForTheOwner()
    {
        var signals = new JobSignals();
        var owner = Guid.NewGuid();
        using var first = signals.Subscribe(owner);
        using var second = signals.Subscribe(owner);
        using var other = signals.Subscribe(Guid.NewGuid());
        using var disposed = signals.Subscribe(owner);
        disposed.Dispose();
        var time = new FakeTimeProvider();
        using var cancellation = new CancellationTokenSource();
        var pollInterval = Timeout.InfiniteTimeSpan;
        var firstWait = first.Signal.WaitAsync(pollInterval, time, cancellation.Token);
        var secondWait = second.Signal.WaitAsync(pollInterval, time, cancellation.Token);
        var otherWait = other.Signal.WaitAsync(pollInterval, time, cancellation.Token);
        var disposedWait = disposed.Signal.WaitAsync(pollInterval, time, cancellation.Token);

        signals.Publish(owner);
        await Task.WhenAll(firstWait, secondWait).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(otherWait.IsCompleted);
        Assert.False(disposedWait.IsCompleted);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => otherWait);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => disposedWait);
    }
}
