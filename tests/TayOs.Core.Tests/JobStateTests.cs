using TayOs.Models;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class JobStateTests
{
    [Theory]
    [InlineData(WorkItemStatus.Queued, false, true, false, true)]
    [InlineData(WorkItemStatus.Running, true, true, false, false)]
    [InlineData(WorkItemStatus.Failed, false, true, true, false)]
    [InlineData(WorkItemStatus.Reconnect, false, true, true, false)]
    [InlineData(WorkItemStatus.Failed, false, false, false, false)]
    [InlineData(WorkItemStatus.Cancelled, false, true, false, false)]
    [InlineData(WorkItemStatus.Completed, false, true, false, false)]
    public void RetryAndCancelReflectJobState(
        WorkItemStatus status, bool cancelRequested, bool replaySafe, bool canRetry, bool canCancel)
    {
        // Arrange
        var progress = new WorkItemProgress("test", "mail", "Synthetic job", status, 0, "Synthetic state",
            DateTimeOffset.UnixEpoch, [], [], CancelRequested: cancelRequested, ReplaySafe: replaySafe);

        // Act
        var actions = (progress.CanRetry, progress.CanCancel);

        // Assert
        Assert.Equal((canRetry, canCancel), actions);
    }
}
