using Microsoft.Extensions.Options;
using TayOs.Testing.Fakes;
using TayOs.Testing.Plugin;
using Xunit;
using static TayOs.Tests.Unit.PrivateAgentRuns;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AgentRunDeadlineTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task AgentTreeTimeoutMustBePositive()
    {
        // Arrange
        var test = new AgentUnitHost
        {
            ConfigureAgents = tayOs => tayOs.Builder.Configuration["AgentRuns:TreeRunTimeout"] = "00:00:00"
        };
        await using var host = test.Build();
        var validator = host.Services.GetRequiredService<IAsyncStartupValidator>();

        // Act
        var error = await Record.ExceptionAsync(async () => await validator.ValidateAsync(default));

        // Assert
        Assert.Contains("AgentRuns:TreeRunTimeout must be positive.", Assert.IsType<OptionsValidationException>(error).Failures);
    }

    [Fact]
    public async Task DeadlineWhileBindingAnUncooperativeToolRequeuesWithoutAResult()
    {
        // Arrange
        var (test, sources, stalled, binding) = StalledBinding();
        var chat = new ScriptedChatClient("Synthetic result.");
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, sources.Owner);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Agent", [Tool(TestAgentTools.Feed, Selected)]));
        sources.DuringResolve = binding;

        // Act
        var running = jobs.RunAsync(run);
        var token = await stalled.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        test.Time.Advance(Deadline);
        var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(10)));

        // Assert
        Assert.Equal("copilot_timeout", Assert.IsType<TransientJobException>(error).ErrorCode);
        Assert.True(token.IsCancellationRequested);
        Assert.False(stalled.Result.Task.IsCompleted);
        Assert.Empty(chat.Runs);
        Assert.Empty(sources.Reads);
        Assert.Null((await user.Agents.History.ReadAsync(run, default))!.Result);
        stalled.Result.TrySetResult();
    }

    [Fact]
    public async Task CallerCancellationWhileBindingIsNotATimeout()
    {
        // Arrange
        var (test, sources, stalled, binding) = StalledBinding();
        var chat = new ScriptedChatClient("Synthetic result.");
        using var cancellation = new CancellationTokenSource();
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, sources.Owner);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Agent", [Tool(TestAgentTools.Feed, Selected)]));
        sources.DuringResolve = binding;

        // Act
        var running = jobs.RunAsync(run, cancellation.Token);
        var token = await stalled.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();
        var error = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(10)));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.True(token.IsCancellationRequested);
        Assert.False(stalled.Result.Task.IsCompleted);
        Assert.Empty(chat.Runs);
        stalled.Result.TrySetResult();
    }

    private static readonly AgentFeedResource Selected = new(Guid.NewGuid());

    private static (AgentUnitHost Test, TestSources Sources, Stall Stalled, Func<AgentToolResource, CancellationToken, Task> Binding)
        StalledBinding()
    {
        var sources = new TestSources(Guid.NewGuid(), Selected);
        var test = new AgentUnitHost
        {
            Sources = sources,
            ConfigureAgents = tayOs => tayOs.Builder.Configuration["AgentRuns:RunTimeout"] = Deadline.ToString()
        };
        var stalled = new Stall();
        return (test, sources, stalled, (_, ct) =>
        {
            stalled.Started.TrySetResult(ct);
            // An uncooperative grant check ignores its token.
            return stalled.Result.Task;
        });
    }

    private sealed class Stall
    {
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
