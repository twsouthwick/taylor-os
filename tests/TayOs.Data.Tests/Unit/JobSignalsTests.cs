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
        // Arrange
        var time = new FakeTimeProvider();
        var signal = new JobSignal();
        var interval = TimeSpan.FromSeconds(5);
        var wait = signal.WaitAsync(interval, time, default);
        time.Advance(interval - TimeSpan.FromMilliseconds(1));
        var completedBeforeDeadline = wait.IsCompleted;
        time.Advance(TimeSpan.FromMilliseconds(1));
        await wait.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        signal.Pulse();

        // Assert
        Assert.False(completedBeforeDeadline);
        Assert.True(signal.WaitAsync(interval, time, default).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task CancellingAWaitDoesNotConsumeTheNextPulse()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var signal = new JobSignal();
        var interval = TimeSpan.FromSeconds(5);
        using var cancellation = new CancellationTokenSource();
        var wait = signal.WaitAsync(interval, time, cancellation.Token);
        await cancellation.CancelAsync();
        var cancellationError = await Record.ExceptionAsync(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));

        // Act
        signal.Pulse();

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(cancellationError);
        Assert.True(signal.WaitAsync(interval, time, default).IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData("inbox")]
    [InlineData("calendar")]
    [InlineData("account")]
    [InlineData("custom")]
    public void AScopedPublishFiresOnlyItsAliasAndBroadWatchForTheOwner(string name)
    {
        // Arrange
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

        // Act
        changes.Publish(owner, topic);

        // Assert
        Assert.True(exact.HasChanged);
        Assert.True(broad.HasChanged);
        Assert.Equal(2, fires);
        Assert.False(otherAlias.HasChanged);
        Assert.False(otherOwner.HasChanged);
        Assert.False(otherTopic.HasChanged);
    }

    [Theory]
    [InlineData("inbox")]
    [InlineData("calendar")]
    [InlineData("account")]
    [InlineData("custom")]
    public void RepeatingAScopedPublishDoesNotFireRetiredCallbacks(string name)
    {
        // Arrange
        var changes = new OwnerChanges(new FakeTimeProvider(), NullLogger<OwnerChanges>.Instance);
        var owner = Guid.NewGuid();
        var topic = new ChangeTopic(name, "personal");
        var fires = 0;
        using var first = changes.Watch(owner, topic).RegisterChangeCallback(_ => fires++, null);
        using var second = changes.Watch(owner, topic).RegisterChangeCallback(_ => fires++, null);
        changes.Publish(owner, topic);

        // Act
        changes.Publish(owner, topic);

        // Assert
        Assert.Equal(2, fires);
    }

    [Theory]
    [InlineData("inbox")]
    [InlineData("calendar")]
    [InlineData("account")]
    [InlineData("custom")]
    public void ABroadPublishDoesNotFireAliasWatches(string name)
    {
        // Arrange
        var changes = new OwnerChanges(new FakeTimeProvider(), NullLogger<OwnerChanges>.Instance);
        var owner = Guid.NewGuid();
        var topic = new ChangeTopic(name, "personal");
        var otherAlias = changes.Watch(owner, new(name, "work"));
        changes.Publish(owner, topic);
        var replacement = changes.Watch(owner, topic);
        var broad = changes.Watch(owner, new(name));

        // Act
        changes.Publish(owner, new(name));

        // Assert
        Assert.True(broad.HasChanged);
        Assert.False(otherAlias.HasChanged);
        Assert.False(replacement.HasChanged);
    }

    [Fact]
    public void PollRetiresAnAbandonedGenerationAtTheDeadline()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var changes = new OwnerChanges(time, NullLogger<OwnerChanges>.Instance);
        var owner = Guid.NewGuid();
        var watch = changes.Watch(owner, ChangeTopic.News);
        var abandoned = changes.Watch(owner, ChangeTopic.Account("abandoned"));
        var fires = 0;
        using var registration = watch.RegisterChangeCallback(_ => fires++, null);
        time.Advance(TimeSpan.FromMilliseconds(4999));
        var changedBeforeDeadline = watch.HasChanged;

        // Act
        time.Advance(TimeSpan.FromMilliseconds(1));

        // Assert
        Assert.False(changedBeforeDeadline);
        Assert.True(watch.HasChanged);
        Assert.True(abandoned.HasChanged);
        Assert.False(changes.Watch(owner, ChangeTopic.Account("abandoned")).HasChanged);
        Assert.Equal(1, fires);
    }

    [Fact]
    public void PublishingAfterAPollFiresOnlyTheReplacementGeneration()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var changes = new OwnerChanges(time, NullLogger<OwnerChanges>.Instance);
        var owner = Guid.NewGuid();
        var fires = 0;
        using var registration = changes.Watch(owner, ChangeTopic.News).RegisterChangeCallback(_ => fires++, null);
        time.Advance(TimeSpan.FromSeconds(5));

        var replacement = changes.Watch(owner, ChangeTopic.News);
        var replacementFires = 0;
        using var replacementRegistration = replacement.RegisterChangeCallback(_ => replacementFires++, null);

        // Act
        changes.Publish(owner, ChangeTopic.News);

        // Assert
        Assert.True(replacement.HasChanged);
        Assert.Equal(1, replacementFires);
        Assert.Equal(1, fires);
    }

    [Fact]
    public void PollDoesNotRefireAGenerationRetiredByPublish()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var changes = new OwnerChanges(time, NullLogger<OwnerChanges>.Instance);
        var owner = Guid.NewGuid();
        var fires = 0;
        using var registration = changes.Watch(owner, ChangeTopic.News).RegisterChangeCallback(_ => fires++, null);
        changes.Publish(owner, ChangeTopic.News);

        // Act
        time.Advance(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(1, fires);
    }
}
