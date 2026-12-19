using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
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

    [Theory]
    [InlineData("inbox")]
    [InlineData("calendar")]
    [InlineData("account")]
    [InlineData("custom")]
    public void AScopedPublishFiresOnlyItsAliasAndBroadWatchForTheOwner(string name)
    {
        var changes = new OwnerChanges(new FakeTimeProvider(), NullLogger<OwnerChanges>.Instance);
        var owner = Guid.NewGuid();
        var topic = new ChangeTopic(name, "personal");
        var exact = changes.Watch(owner, topic);
        var broad = changes.Watch(owner, new(name));
        var otherAlias = changes.Watch(owner, new(name, "work"));
        var otherOwner = changes.Watch(Guid.NewGuid(), topic);
        var otherTopic = changes.Watch(owner, ChangeTopic.Jobs);
        var fires = 0;
        using var first = exact.RegisterChangeCallback(_ => fires++, null);
        using var second = changes.Watch(owner, topic).RegisterChangeCallback(_ => fires++, null);
        using var disposed = exact.RegisterChangeCallback(_ => fires += 100, null);
        disposed.Dispose();

        changes.Publish(owner, topic);
        changes.Publish(owner, topic);

        Assert.True(exact.HasChanged);
        Assert.True(broad.HasChanged);
        Assert.Equal(2, fires);
        Assert.False(otherAlias.HasChanged);
        Assert.False(otherOwner.HasChanged);
        Assert.False(otherTopic.HasChanged);
        changes.Publish(owner, new(name));
        Assert.False(otherAlias.HasChanged);
        Assert.False(changes.Watch(owner, topic).HasChanged);
    }

    [Fact]
    public void PollRetiresAnAbandonedGenerationWithoutAffectingItsReplacement()
    {
        var time = new FakeTimeProvider();
        var changes = new OwnerChanges(time, NullLogger<OwnerChanges>.Instance);
        var owner = Guid.NewGuid();
        changes.Publish(owner, ChangeTopic.News);
        var watch = changes.Watch(owner, ChangeTopic.News);
        var abandoned = changes.Watch(owner, ChangeTopic.Account("abandoned"));
        var fires = 0;
        using var registration = watch.RegisterChangeCallback(_ => fires++, null);

        time.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.False(watch.HasChanged);
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(watch.HasChanged);
        Assert.True(abandoned.HasChanged);
        Assert.False(changes.Watch(owner, ChangeTopic.Account("abandoned")).HasChanged);

        var replacement = changes.Watch(owner, ChangeTopic.News);
        var replacementFires = 0;
        using var replacementRegistration = replacement.RegisterChangeCallback(_ => replacementFires++, null);
        changes.Publish(owner, ChangeTopic.News);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(replacement.HasChanged);
        Assert.Equal(1, replacementFires);
        Assert.Equal(1, fires);
    }
}
