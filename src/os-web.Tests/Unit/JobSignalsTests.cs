using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class JobSignalsTests
{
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
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pollInterval = Timeout.InfiniteTimeSpan;
        var firstWait = first.Signal.WaitAsync(pollInterval, timeout.Token);
        var secondWait = second.Signal.WaitAsync(pollInterval, timeout.Token);
        var otherWait = other.Signal.WaitAsync(pollInterval, timeout.Token);
        var disposedWait = disposed.Signal.WaitAsync(pollInterval, timeout.Token);

        signals.Publish(owner);
        await Task.WhenAll(firstWait, secondWait);
        await timeout.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => otherWait);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => disposedWait);
    }
}
