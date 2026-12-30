using TayOs.Models;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class WorkItemProgressTests
{
    [Theory]
    [InlineData(WorkItemStatus.Queued, false)]
    [InlineData(WorkItemStatus.Running, false)]
    [InlineData(WorkItemStatus.Completed, true)]
    [InlineData(WorkItemStatus.Failed, true)]
    [InlineData(WorkItemStatus.Cancelled, true)]
    [InlineData(WorkItemStatus.Reconnect, true)]
    public void OnlyQueuedAndRunningWorkIsActive(WorkItemStatus status, bool terminal)
    {
        // Arrange
        var progress = Progress(status);

        // Act
        var (isTerminal, canCancel) = (progress.IsTerminal, progress.CanCancel);

        // Assert
        Assert.Equal(terminal, isTerminal);
        Assert.Equal(!terminal, canCancel);
    }

    [Fact]
    public void ActiveWorkCanBeCancelledOnlyOnce()
    {
        // Arrange
        var progress = Progress(WorkItemStatus.Running, cancelRequested: true);

        // Act
        var canCancel = progress.CanCancel;

        // Assert
        Assert.False(canCancel);
    }

    [Theory]
    [InlineData(WorkItemStatus.Failed, true, true)]
    [InlineData(WorkItemStatus.Reconnect, true, true)]
    [InlineData(WorkItemStatus.Failed, false, false)]
    [InlineData(WorkItemStatus.Reconnect, false, false)]
    [InlineData(WorkItemStatus.Completed, true, false)]
    [InlineData(WorkItemStatus.Cancelled, true, false)]
    [InlineData(WorkItemStatus.Running, true, false)]
    [InlineData(WorkItemStatus.Queued, true, false)]
    public void OnlyFailedOrReconnectReplaySafeWorkCanBeRetried(WorkItemStatus status, bool replaySafe, bool canRetry)
    {
        // Arrange
        var progress = Progress(status, replaySafe: replaySafe);

        // Act
        var retryable = progress.CanRetry;

        // Assert
        Assert.Equal(canRetry, retryable);
    }

    [Theory]
    [InlineData(WorkItemStatus.Queued, "Queued")]
    [InlineData(WorkItemStatus.Running, "Running")]
    [InlineData(WorkItemStatus.Completed, "Completed")]
    [InlineData(WorkItemStatus.Failed, "Failed")]
    [InlineData(WorkItemStatus.Cancelled, "Cancelled")]
    [InlineData(WorkItemStatus.Reconnect, "Reconnect")]
    public void StatusLabelNamesTheStatus(WorkItemStatus status, string label)
    {
        // Arrange
        var progress = Progress(status);

        // Act
        var statusLabel = progress.StatusLabel;

        // Assert
        Assert.Equal(label, statusLabel);
    }

    private static WorkItemProgress Progress(WorkItemStatus status, bool replaySafe = false, bool cancelRequested = false) =>
        new("id", "dashboard", "Synthetic", status, 0, "", DateTimeOffset.UnixEpoch, [], [],
            CancelRequested: cancelRequested, ReplaySafe: replaySafe);
}
