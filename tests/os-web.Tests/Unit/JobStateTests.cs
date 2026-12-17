using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using Xunit;

namespace TayOs.Tests;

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
        var progress = new WorkItemProgress("test", "mail", "Synthetic job", status, 0, "Synthetic state",
            new FakeTimeProvider().GetUtcNow(), [], [], CancelRequested: cancelRequested, ReplaySafe: replaySafe);

        Assert.Equal(canRetry, progress.CanRetry);
        Assert.Equal(canCancel, progress.CanCancel);
    }
}
