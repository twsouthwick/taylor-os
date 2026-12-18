// Asserts the evaluation-only Copilot SDK session settings Taylor OS relies on.
#pragma warning disable MCPSDK001
using Microsoft.Copilot;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.Services;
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
    }

    private static CopilotAgentFactory Factory(string? token) =>
        new(Options.Create(new CopilotOptions { GitHubToken = token }),
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero)));
}
