using Microsoft.Extensions.AI;
using TayOs.Services;
using TayOs.Ai;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotAgentTests
{
    [Fact]
    public async Task ReturnsTheFinalReplyAndSendsOnlyTheUserPrompt()
    {
        // Arrange
        string? sent = null;
        var agent = Agent((prompt, _) =>
        {
            sent = prompt;
            return Task.FromResult(new CopilotTurn("{\"category\":\"newsletter\"}", false));
        });

        // Act
        var response = await agent.RunAsync([new ChatMessage(ChatRole.System, "ignored"), new ChatMessage(ChatRole.User, "Synthetic subject")]);

        // Assert
        Assert.Equal("{\"category\":\"newsletter\"}", response.Text);
        Assert.Equal("Synthetic subject", sent);
    }

    [Fact]
    public async Task AMissingReplyIsReturnedEmptySoValidationFailsClosed()
    {
        // Arrange
        var agent = Agent((_, _) => Task.FromResult(new CopilotTurn(null, false)));

        // Act
        var response = await agent.RunAsync("Synthetic subject");

        // Assert
        Assert.Equal(string.Empty, response.Text);
    }

    [Fact]
    public async Task SdkFailuresBecomeProviderNeutralFailures()
    {
        // Arrange
        var state = new CopilotSessionErrors();
        state.Observe(CopilotSessionErrorsTests.Error("rate_limit", null));
        var cause = new InvalidOperationException("Synthetic SDK failure.");
        var agent = Agent((_, _) => Task.FromException<CopilotTurn>(cause), state);

        // Act
        var failure = await Assert.ThrowsAsync<CopilotServiceException>(() => agent.RunAsync("Synthetic subject"));

        // Assert
        Assert.Equal(CopilotFailure.RateLimited, failure.Failure);
        Assert.Same(cause, failure.InnerException);
    }

    [Fact]
    public async Task CancellationIsNotTranslated()
    {
        // Arrange
        var agent = Agent(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Unreachable.");
        });
        using var cancellation = new CancellationTokenSource();

        var run = agent.RunAsync("Synthetic subject", cancellationToken: cancellation.Token);

        // Act
        await cancellation.CancelAsync();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task ADeniedToolAttemptFailsEvenWhenTheRunSucceeds()
    {
        // Arrange
        var state = new CopilotSessionErrors();
        state.RecordToolAttempt();
        var agent = Agent((_, _) => Task.FromResult(new CopilotTurn("{\"category\":\"newsletter\"}", false)), state);

        // Act & Assert
        await Assert.ThrowsAsync<AgentToolUseException>(() => agent.RunAsync("Synthetic subject"));
    }

    [Fact]
    public async Task AFinalReplyThatRequestsToolsFails()
    {
        // Arrange
        var agent = Agent((_, _) => Task.FromResult(new CopilotTurn("{}", true)));

        // Act & Assert
        await Assert.ThrowsAsync<AgentToolUseException>(() => agent.RunAsync("Synthetic subject"));
    }

    [Fact]
    public async Task StreamingIsNotSupported()
    {
        // Arrange
        var agent = Agent((_, _) => Task.FromResult(new CopilotTurn("unused", false)));
        // Act
        var failure = await Record.ExceptionAsync(async () =>
        {
            await foreach (var _ in agent.RunStreamingAsync("Synthetic subject"))
            {
            }
        });

        // Assert
        Assert.IsType<NotSupportedException>(failure);
    }

    private static CopilotAgent Agent(CopilotTurnRunner run, CopilotSessionErrors? state = null) =>
        new("synthetic", run, state ?? new CopilotSessionErrors());
}
