using Microsoft.Extensions.Time.Testing;
using TayOs.Services;
using Xunit;

namespace TayOs.Data.Tests;

[Trait("Category", "Unit")]
public sealed class JobSignalTests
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
}
