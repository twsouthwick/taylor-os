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
    public async Task SessionsDisableAmbientCapabilitiesAndExposeNoToolsByDefault()
    {
        // Arrange
        var state = new CopilotSessionErrors();
        await using var factory = Factory(token: "synthetic-token");

        // Act
        var options = factory.CreateSessionOptions(Request, state);

        // Assert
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
    }

    [Fact]
    public async Task ASessionExposesOnlyTheRequestsOwnToolDefinitions()
    {
        // Arrange
        var state = new CopilotSessionErrors();
        await using var factory = Factory(token: "synthetic-token");
        var tool = Microsoft.Extensions.AI.AIFunctionFactory.Create(() => "ok", "list_group");

        // Act
        var options = factory.CreateSessionOptions(Request with { Tools = [tool] }, state);

        // Assert
        Assert.Equal(["custom:list_group"], options.Tools!.AvailableTools!);
        Assert.Same(tool, Assert.Single(options.Tools.Definitions!));
    }

    [Theory]
    [InlineData(false, "shell", "deny")]
    [InlineData(true, "shell", "deny")]
    [InlineData(true, "list_group", "allow")]
    public async Task ThePreToolHookDeniesAndRecordsUnexposedTools(bool exposeTool, string toolName, string decision)
    {
        // Arrange
        var state = new CopilotSessionErrors();
        await using var factory = Factory(token: "synthetic-token");
        var tool = Microsoft.Extensions.AI.AIFunctionFactory.Create(() => "ok", "list_group");
        var options = factory.CreateSessionOptions(Request with { Tools = exposeTool ? [tool] : [] }, state);

        // Act
        var attemptedBefore = state.ToolAttempted;
        var result = await options.Hooks!.Handlers!.OnPreToolUse!(new PreToolUseHookInput { ToolName = toolName }, null!);

        // Assert
        Assert.False(attemptedBefore);
        Assert.Equal(decision, result!.PermissionDecision);
        Assert.Equal(decision == "deny", state.ToolAttempted);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("has space")]
    public async Task WithoutAValidTokenAgentsAreNotCreated(string? token)
    {
        // Arrange
        await using var factory = Factory(token);

        // Act & Assert
        await Assert.ThrowsAsync<AiProviderNotConfiguredException>(() => factory.CreateAsync(Guid.NewGuid(), Request, default).AsTask());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRuntimeIsInProcessAndAuthenticatesOnlyWithTheConfiguredToken(bool discardSessionFiles)
    {
        // Arrange
        const string token = "synthetic-token";
        await using var factory = Factory(token);

        // Act
        var client = factory.CreateClientOptions(token, discardSessionFiles);

        // Assert
        Assert.IsType<InProcessRuntimeConnection>(client.Runtime);
        Assert.Equal(token, client.GitHub!.Token);
        Assert.False(client.GitHub.UseLoggedInUser);
        Assert.Equal(discardSessionFiles, client.SessionFs is not null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyRunSessionsDiscardRuntimeSessionFiles(bool discard)
    {
        // Arrange
        await using var factory = Factory(token: "synthetic-token");
        var request = Request with { DiscardSessionFiles = discard };

        // Act
        var session = factory.CreateSessionOptions(request, new CopilotSessionErrors());

        // Assert
        Assert.Equal(discard, session.State!.CreateSessionFsProvider is not null);
        if (discard)
        {
            Assert.False(session.State.InfiniteSessions!.Enabled);
            Assert.False(session.State.Memory!.Enabled);
        }
    }

    [Fact]
    public async Task ADiscardingSessionFileSystemDoesNotRetainAppends()
    {
        // Arrange
        await using var factory = Factory(token: "synthetic-token");
        var options = factory.CreateSessionOptions(Request with { DiscardSessionFiles = true }, new CopilotSessionErrors());
        var files = (Microsoft.Copilot.Rpc.ISessionFsHandler)options.State!.CreateSessionFsProvider!(null!);
        const string path = "/session/events.jsonl";

        // Act
        var written = await files.AppendFileAsync(new() { Path = path, Content = "Synthetic tool event." }, default);

        // Assert
        Assert.Null(written);
        var lookup = await files.ExistsAsync(new() { Path = path }, default);
        Assert.False(lookup.Exists);
    }

    [Fact]
    public async Task NativeAgentRunSessionsDiscardJournalsWithoutChangingOrdinarySessions()
    {
        // Arrange
        using var directory = new SessionDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var factory = new CopilotAgentFactory(Options.Create(new CopilotOptions { BaseDirectory = directory.Path }), TimeProvider.System);
        await using var runClient = NativeClient(factory, discard: true);
        await using var ordinaryClient = NativeClient(factory, discard: false);
        await runClient.StartAsync(timeout.Token);
        await ordinaryClient.StartAsync(timeout.Token);
        var ordinary = factory.CreateSessionOptions(Request, new CopilotSessionErrors());
        ordinary.Name = "Synthetic ordinary session";
        await using (var session = await ordinaryClient.CreateSessionAsync(ordinary, timeout.Token))
        {
            await session.LogAsync("synthetic ordinary event", ephemeral: false, cancellationToken: timeout.Token);
        }
        var run = factory.CreateSessionOptions(Request with { DiscardSessionFiles = true }, new CopilotSessionErrors());
        run.Name = "Synthetic private session";

        // Act
        await using (var session = await runClient.CreateSessionAsync(run, timeout.Token))
        {
            await session.LogAsync("synthetic private tool event", ephemeral: false, cancellationToken: timeout.Token);
        }

        // Assert
        var logs = Directory.GetFiles(directory.Path, "*.jsonl", SearchOption.AllDirectories);
        Assert.Contains(logs, log => File.ReadAllText(log).Contains("synthetic ordinary event"));
        Assert.DoesNotContain(logs, log => File.ReadAllText(log).Contains("synthetic private tool event"));
    }

    private static CopilotClient NativeClient(CopilotAgentFactory factory, bool discard)
    {
        var options = factory.CreateClientOptions("synthetic-token", discard);
        options.InternalTestOptions = new()
        {
            CopilotApiUrl = "http://127.0.0.1:1",
            GitHubApiUrl = "http://127.0.0.1:1"
        };
        return new CopilotClient(options);
    }

    private sealed class SessionDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("tayos-run-privacy-");

        public string Path => _directory.FullName;

        public void Dispose() => _directory.Delete(recursive: true);
    }

    private static CopilotAgentFactory Factory(string? token) =>
        new(Options.Create(new CopilotOptions { GitHubToken = token }),
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero)));
}
