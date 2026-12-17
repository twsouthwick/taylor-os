using Microsoft.Extensions.AI;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotAgentTests
{
    [Fact]
    public async Task ReturnsTheFinalReplyAndSendsOnlyTheUserPrompt()
    {
        string? sent = null;
        var agent = Agent((prompt, _) =>
        {
            sent = prompt;
            return Task.FromResult(new CopilotTurn("{\"category\":\"newsletter\"}", false));
        });

        var response = await agent.RunAsync([new ChatMessage(ChatRole.System, "ignored"), new ChatMessage(ChatRole.User, "Synthetic subject")]);

        Assert.Equal("{\"category\":\"newsletter\"}", response.Text);
        Assert.Equal("Synthetic subject", sent);
    }

    [Fact]
    public async Task AMissingReplyIsReturnedEmptySoValidationFailsClosed()
    {
        var agent = Agent((_, _) => Task.FromResult(new CopilotTurn(null, false)));

        Assert.Equal(string.Empty, (await agent.RunAsync("Synthetic subject")).Text);
    }

    [Fact]
    public async Task SdkFailuresBecomeProviderNeutralFailures()
    {
        var state = new CopilotSessionErrors();
        state.Observe(CopilotSessionErrorsTests.Error("rate_limit", null));
        var cause = new InvalidOperationException("Synthetic SDK failure.");
        var agent = Agent((_, _) => Task.FromException<CopilotTurn>(cause), state);

        var failure = await Assert.ThrowsAsync<CopilotServiceException>(() => agent.RunAsync("Synthetic subject"));

        Assert.Equal(CopilotFailure.RateLimited, failure.Failure);
        Assert.Same(cause, failure.InnerException);
    }

    [Fact]
    public async Task AnEntitlementFailureMarksTheAuthorizationForReconnect()
    {
        var state = new CopilotSessionErrors();
        state.Observe(CopilotSessionErrorsTests.Error("authentication", 401));
        var rejected = 0;
        var agent = new CopilotAgent("synthetic", (_, _) => Task.FromException<CopilotTurn>(new InvalidOperationException()), state,
            _ =>
            {
                rejected++;
                return ValueTask.CompletedTask;
            });

        var failure = await Assert.ThrowsAsync<CopilotServiceException>(() => agent.RunAsync("Synthetic subject"));

        Assert.Equal(CopilotFailure.Entitlement, failure.Failure);
        Assert.Equal(1, rejected);
    }

    [Fact]
    public async Task AMissingAuthorizationFromTheTokenProviderIsReportedAsSuch()
    {
        var state = new CopilotSessionErrors();
        state.RecordFailure(new GitHubAuthorizationRequiredException());
        var agent = Agent((_, _) => Task.FromException<CopilotTurn>(new InvalidOperationException("Session rejected.")), state);

        await Assert.ThrowsAsync<GitHubAuthorizationRequiredException>(() => agent.RunAsync("Synthetic subject"));
    }

    [Fact]
    public async Task CancellationIsNotTranslated()
    {
        var agent = Agent(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Unreachable.");
        });
        using var cancellation = new CancellationTokenSource();

        var run = agent.RunAsync("Synthetic subject", cancellationToken: cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task ADeniedToolAttemptFailsEvenWhenTheRunSucceeds()
    {
        var state = new CopilotSessionErrors();
        state.RecordToolAttempt();
        var agent = Agent((_, _) => Task.FromResult(new CopilotTurn("{\"category\":\"newsletter\"}", false)), state);

        await Assert.ThrowsAsync<AgentToolUseException>(() => agent.RunAsync("Synthetic subject"));
    }

    [Fact]
    public async Task AFinalReplyThatRequestsToolsFails()
    {
        var agent = Agent((_, _) => Task.FromResult(new CopilotTurn("{}", true)));

        await Assert.ThrowsAsync<AgentToolUseException>(() => agent.RunAsync("Synthetic subject"));
    }

    [Fact]
    public async Task StreamingIsNotSupported()
    {
        var agent = Agent((_, _) => Task.FromResult(new CopilotTurn("unused", false)));

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await foreach (var _ in agent.RunStreamingAsync("Synthetic subject"))
            {
            }
        });
    }

    private static CopilotAgent Agent(CopilotTurnRunner run, CopilotSessionErrors? state = null) =>
        new("synthetic", run, state ?? new CopilotSessionErrors());
}
