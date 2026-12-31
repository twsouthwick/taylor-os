using Xunit;

namespace TayOs.Testing.Fakes.Tests;

[Trait("Category", "Unit")]
public sealed class ScriptedHttpHandlerTests
{
    [Fact]
    public async Task AResponseWaitingForCancellationSignalsItBeforeTheRequestFails()
    {
        // Arrange
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? signalledWhenFailed = null;
        using var request = new CancellationTokenSource();
        var response = WithInlineResumption(Observe);

        // Act
        request.Cancel();

        // Assert
        await response;
        Assert.True(signalledWhenFailed);

        async Task Observe()
        {
            try
            {
                await ScriptedHttpHandler.UntilCancelledAsync(cancelled, request.Token);
            }
            catch (OperationCanceledException)
            {
                signalledWhenFailed = cancelled.Task.IsCompleted;
            }
        }
    }

    /// <summary>
    /// Starts <paramref name="start"/> so it resumes inside the cancellation callback that wakes it, before the token's
    /// remaining callbacks run. A busy thread pool can let a response resume that early.
    /// </summary>
    private static Task WithInlineResumption(Func<Task> start)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new InlineContext());
        try
        {
            return start();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private sealed class InlineContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }
}
