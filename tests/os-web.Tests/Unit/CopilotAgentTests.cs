using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotAgentTests
{
    [Fact]
    public async Task ReturnsTheInnerResponse()
    {
        var agent = new CopilotAgent(new FakeAIAgent("{\"category\":\"newsletter\"}"), new CopilotSessionErrors());

        Assert.Equal("{\"category\":\"newsletter\"}", (await agent.RunAsync("Synthetic subject")).Text);
    }

    [Fact]
    public async Task SdkFailuresBecomeProviderNeutralFailures()
    {
        var errors = new CopilotSessionErrors();
        errors.Observe(CopilotSessionErrorsTests.Error("rate_limit", null));
        var cause = new InvalidOperationException("Synthetic SDK failure.");
        var agent = new CopilotAgent(new FakeAIAgent(cause), errors);

        var failure = await Assert.ThrowsAsync<CopilotServiceException>(() => agent.RunAsync("Synthetic subject"));

        Assert.Equal(CopilotFailure.RateLimited, failure.Failure);
        Assert.Same(cause, failure.InnerException);
    }

    [Fact]
    public async Task CancellationIsNotTranslated()
    {
        var agent = new CopilotAgent(new FakeAIAgent(FakeAIAgent.WaitForCancellation), new CopilotSessionErrors());
        using var cancellation = new CancellationTokenSource();

        var run = agent.RunAsync("Synthetic subject", cancellationToken: cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task ADeniedToolAttemptFailsEvenWhenTheRunSucceeds()
    {
        var errors = new CopilotSessionErrors();
        errors.RecordToolAttempt();
        var agent = new CopilotAgent(new FakeAIAgent("{\"category\":\"newsletter\"}"), errors);

        await Assert.ThrowsAsync<AgentToolUseException>(() => agent.RunAsync("Synthetic subject"));
    }

    [Fact]
    public async Task StreamingIsNotSupported()
    {
        var agent = new CopilotAgent(new FakeAIAgent("unused"), new CopilotSessionErrors());

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await foreach (var _ in agent.RunStreamingAsync("Synthetic subject"))
            {
            }
        });
    }

    [Fact]
    public async Task DisposingTheAgentDisposesTheInnerAgent()
    {
        var inner = new DisposableAgent(new FakeAIAgent());
        var agent = new CopilotAgent(inner, new CopilotSessionErrors());

        await agent.DisposeAsync();

        Assert.True(inner.Disposed);
    }

    private sealed class DisposableAgent(AIAgent inner) : DelegatingAIAgent(inner), IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
