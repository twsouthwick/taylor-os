// Asserts the evaluation-only Copilot SDK session settings Taylor OS relies on.
#pragma warning disable MCPSDK001
using Microsoft.Copilot;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.Services;
using TayOs.Ai;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotAgentFactoryTests
{
    private static readonly AgentRequest Request = new("synthetic", "Synthetic instructions.");

    [Fact]
    public async Task SessionsAllowNoToolsAndDenyEveryAttempt()
    {
        var state = new CopilotSessionErrors();
        await using var factory = Factory(token: "synthetic-token");
        var options = factory.CreateSessionOptions(Request, state);

        Assert.Empty(options.Tools!.AvailableTools!);
        Assert.False(options.EnableConfigDiscovery);
        Assert.False(options.Skills!.Enabled);
        Assert.False(options.Extensions!.Enabled);
        Assert.False(options.Hooks!.EnableRepositoryHooks);
        Assert.False(options.Hooks.EnableHostHooks);
        Assert.False(options.Git!.EnableHostGitOperations);
        Assert.True(options.Instructions!.SkipCustomInstructions);
        Assert.False(options.State!.EnableCrossSessionStore);
        Assert.False(options.GitHub!.TelemetryEnabled);
        Assert.Equal("Synthetic instructions.", options.SystemMessage!.Content);
        Assert.False(state.ToolAttempted);

        var hook = await options.Hooks.Handlers!.OnPreToolUse!(new PreToolUseHookInput { ToolName = "shell" }, null!);

        Assert.Equal("deny", hook!.PermissionDecision);
        Assert.True(state.ToolAttempted);
    }

    [Fact]
    public async Task ASessionGetsOnlyItsRequestsOwnToolsAndApprovesNothingElse()
    {
        var state = new CopilotSessionErrors();
        await using var factory = Factory(token: "synthetic-token");
        var tool = Microsoft.Extensions.AI.AIFunctionFactory.Create(() => "ok", "list_group");
        var options = factory.CreateSessionOptions(Request with { Tools = [tool] }, state);

        Assert.Equal(["custom:list_group"], options.Tools!.AvailableTools!);
        Assert.Same(tool, Assert.Single(options.Tools.Definitions!));
        var allowed = await options.Hooks!.Handlers!.OnPreToolUse!(new PreToolUseHookInput { ToolName = "list_group" }, null!);
        Assert.Equal("allow", allowed!.PermissionDecision);
        Assert.False(state.ToolAttempted);

        var denied = await options.Hooks.Handlers.OnPreToolUse!(new PreToolUseHookInput { ToolName = "shell" }, null!);
        Assert.Equal("deny", denied!.PermissionDecision);
        Assert.True(state.ToolAttempted);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("has space")]
    public async Task WithoutAValidTokenAgentsAreNotCreated(string? token)
    {
        await using var factory = Factory(token);

        await Assert.ThrowsAsync<AiProviderNotConfiguredException>(
            () => factory.CreateAsync(Guid.NewGuid(), Request, default).AsTask());
    }

    [Fact]
    public async Task TheRuntimeIsInProcessAndAuthenticatesOnlyWithTheConfiguredToken()
    {
        const string token = "synthetic-token";
        await using var factory = Factory(token);
        var client = factory.CreateClientOptions(token);

        Assert.IsType<InProcessRuntimeConnection>(client.Runtime);
        Assert.Equal(token, client.GitHub!.Token);
        Assert.False(client.GitHub.UseLoggedInUser);
        Assert.Null(client.SessionFs);
    }

    [Fact]
    public async Task RunSessionsDoNotKeepRuntimeSessionFiles()
    {
        await using var factory = Factory(token: "synthetic-token");
        var ordinary = factory.CreateSessionOptions(Request, new CopilotSessionErrors());
        Assert.Null(ordinary.State!.CreateSessionFsProvider);

        var run = factory.CreateSessionOptions(Request with { DiscardSessionFiles = true }, new CopilotSessionErrors());
        Assert.NotNull(factory.CreateClientOptions("synthetic-token", discardSessionFiles: true).SessionFs);
        Assert.False(run.State!.InfiniteSessions!.Enabled);
        Assert.False(run.State.Memory!.Enabled);
        var files = (Microsoft.Copilot.Rpc.ISessionFsHandler)run.State.CreateSessionFsProvider!(null!);
        var written = await files.AppendFileAsync(new() { Path = "/session/events.jsonl", Content = "Synthetic tool event." }, default);
        Assert.Null(written);
        var lookup = await files.ExistsAsync(new() { Path = "/session/events.jsonl" }, default);
        Assert.False(lookup.Exists);
    }

    [Fact]
    public async Task NativeAgentRunSessionsDiscardJournalsWithoutChangingOrdinarySessions()
    {
        var directory = Directory.CreateTempSubdirectory("tayos-run-privacy-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var factory = new CopilotAgentFactory(Options.Create(new CopilotOptions { BaseDirectory = directory.FullName }), TimeProvider.System);
            CopilotClient CreateClient(bool discard)
            {
                var clientOptions = factory.CreateClientOptions("synthetic-token", discard);
                clientOptions.InternalTestOptions = new()
                {
                    CopilotApiUrl = "http://127.0.0.1:1",
                    GitHubApiUrl = "http://127.0.0.1:1"
                };
                return new CopilotClient(clientOptions);
            }
            await using var runClient = CreateClient(true);
            await using var ordinaryClient = CreateClient(false);
            await runClient.StartAsync(timeout.Token);
            await ordinaryClient.StartAsync(timeout.Token);
            var run = factory.CreateSessionOptions(Request with { DiscardSessionFiles = true }, new CopilotSessionErrors());
            var ordinary = factory.CreateSessionOptions(Request, new CopilotSessionErrors());
            run.Name = "Synthetic private session";
            ordinary.Name = "Synthetic ordinary session";
            await using (var session = await runClient.CreateSessionAsync(run, timeout.Token))
            {
                await session.LogAsync("synthetic private tool event", ephemeral: false, cancellationToken: timeout.Token);
            }
            await using (var session = await ordinaryClient.CreateSessionAsync(ordinary, timeout.Token))
            {
                await session.LogAsync("synthetic ordinary event", ephemeral: false, cancellationToken: timeout.Token);
            }

            var logs = directory.GetFiles("*.jsonl", SearchOption.AllDirectories);
            Assert.Contains(logs, log => File.ReadAllText(log.FullName).Contains("synthetic ordinary event"));
            Assert.DoesNotContain(logs, log => File.ReadAllText(log.FullName).Contains("synthetic private tool event"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static CopilotAgentFactory Factory(string? token) =>
        new(Options.Create(new CopilotOptions { GitHubToken = token }),
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero)));
}
