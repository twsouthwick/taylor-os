using Microsoft.Extensions.AI;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AiJobRepliesTests
{
    [Fact]
    public async Task CancellationEndsTheWaitEvenWhenTheChatClientIgnoresIt()
    {
        var ignored = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource();

        var run = AiJobReplies.RunAsync(() => ignored.Task, deadline.Token);
        await deadline.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(ignored.Task.IsCompleted);
    }
}
