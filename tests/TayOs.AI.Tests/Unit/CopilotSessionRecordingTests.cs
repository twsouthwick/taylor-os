using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Ai;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotSessionRecordingTests
{
    private const string Secret = "SyntheticOpaqueToken789";
    private static readonly JobResult Done = new([], [], 1, 0);

    [Fact]
    public async Task JobSessionsAreJournaledInOrderUnderTheJobOwnerAndRedacted()
    {
        // Arrange
        await using var test = new Harness();
        var job = test.Job();
        var tool = AIFunctionFactory.Create((string sender) => $"3 messages from {sender}", "count_messages");
        var request = new AgentRequest("synthetic-agent", "Be brief.") { Tools = [tool] };

        // Act
        var (text, openDuringAttempt, activeAfterAttempt) = await RunWithinAttemptAsync();

        // Assert
        Assert.Equal("Done counting.", text);
        Assert.Equal(1, openDuringAttempt);
        Assert.Equal(0, test.OpenUsers);
        Assert.False(activeAfterAttempt);
        var started = Assert.Single(test.Store.Sessions);
        Assert.Equal((job.OwnerId, job.Id, job.Attempts, "synthetic-agent", "synthetic-model"),
            (started.OwnerId, started.JobId, started.Attempt, started.Agent, started.Model));
        Assert.Equal(
            [
                (1L, CopilotSessionEventType.UserMessage), (2L, CopilotSessionEventType.ToolCall),
                (3L, CopilotSessionEventType.ToolResult), (4L, CopilotSessionEventType.AssistantMessage)
            ],
            test.Store.Events.Select(e => (e.Sequence, e.Type)));
        Assert.All(test.Store.Events, e => Assert.Equal((job.OwnerId, started.Id), (e.OwnerId, e.SessionId)));
        Assert.Equal("news@example.test", (string?)test.Store.Events[1].Payload["arguments"]!["sender"]);
        Assert.Equal("3 messages from news@example.test", (string?)test.Store.Events[2].Payload["result"]);
        Assert.DoesNotContain(Secret, string.Join('\n', test.Store.Events.Select(e => e.Payload.ToJsonString())), StringComparison.Ordinal);

        async Task<(string Text, int OpenUsers, bool ActiveAfterAttempt)> RunWithinAttemptAsync()
        {
            string text;
            int openUsers;
            using (test.Journal.Begin(job.OwnerId, job.Id, job.Attempts))
            {
                var agent = await test.Agents.CreateAsync(job.OwnerId, request, default);
                var session = await agent.CreateSessionAsync();
                var reply = await agent.RunAsync($"Count mail. Authorization: Bearer {Secret}", session);
                (text, openUsers) = (reply.Text, test.OpenUsers);
            }
            return (text, openUsers, CopilotSessionJournal.Active is not null);
        }
    }

    [Fact]
    public async Task ToolImagesAreNeverJournaled()
    {
        // Arrange
        await using var test = new Harness();
        var job = test.Job();
        byte[] image = [0xFF, 0xD8, 0xFF, .. "SyntheticImageBytes"u8.ToArray()];
        using var attempt = test.Journal.Begin(job.OwnerId, job.Id, job.Attempts);
        var tool = AIFunctionFactory.Create((string sender) =>
            (AIContent[])[new TextContent($$"""{"status":"available","credential":"{{Secret}}"}"""),
                new DataContent(image, "image/jpeg")], "read_camera");
        var agent = await test.Agents.CreateAsync(job.OwnerId,
            new AgentRequest("synthetic-agent", "Be brief.") { Tools = [tool] }, default);
        var session = await agent.CreateSessionAsync();

        // Act
        await agent.RunAsync("Read the camera.", session);

        // Assert
        var result = test.Store.Events.Single(e => e.Type == CopilotSessionEventType.ToolResult).Payload["result"]!;
        Assert.Equal("""{"omitted":"binary"}""", result[1]!.ToJsonString());
        Assert.Contains("available", (string?)result[0]);
        var journal = string.Join('\n', test.Store.Events.Select(e => e.Payload.ToJsonString()));
        Assert.DoesNotContain(Convert.ToBase64String(image), journal, StringComparison.Ordinal);
        Assert.DoesNotContain("data:image", journal, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, journal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentsOutsideAJobAreNotJournaled()
    {
        // Arrange
        await using var test = new Harness();
        var outside = await test.Agents.CreateAsync(Guid.NewGuid(), new AgentRequest("synthetic-agent", "Be brief."), default);

        // Act
        await outside.RunAsync("Synthetic prompt.");

        // Assert
        Assert.Empty(test.Store.Sessions);
        Assert.Empty(test.Store.Events);
        Assert.Equal(1, test.Created);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatingAnAgentForAnotherOwnerDuringAJobFailsClosed(bool privateTurn)
    {
        // Arrange
        await using var test = new Harness();
        var job = test.Job();
        using var attempt = test.Journal.Begin(job.OwnerId, job.Id, job.Attempts);
        var request = new AgentRequest("synthetic-agent", "Be brief.") { SuppressSessionJournal = privateTurn };

        // Act
        var failure = await Record.ExceptionAsync(() => test.Agents.CreateAsync(Guid.NewGuid(), request, default).AsTask());

        // Assert
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Empty(test.Store.Sessions);
        Assert.Empty(test.Store.Events);
        Assert.Equal(0, test.Created);
    }

    [Fact]
    public async Task PrivateTurnUsesTheHostDeadlineAndDoesNotJournalPromptsToolsOrReplies()
    {
        // Arrange
        await using var test = new Harness();
        var job = test.Job();
        var clock = new FakeTimeProvider();
        using var attempt = test.Journal.Begin(job.OwnerId, job.Id, job.Attempts);
        using var chat = new CopilotChatClient(test.Agents, Options.Create(new CopilotOptions
        {
            RunTimeout = TimeSpan.FromSeconds(2)
        }), clock, TestUsers.Features(job.OwnerId));
        var tool = AIFunctionFactory.Create((string sender) =>
        {
            clock.Advance(TimeSpan.FromSeconds(3));
            return $"Synthetic private tool result for {sender}";
        }, "count_messages");
        var options = new ChatOptions
        {
            Tools = [tool],
            AdditionalProperties = new()
            {
                [AiChatOptions.TurnTimeout] = TimeSpan.FromSeconds(5),
                [AiChatOptions.SuppressSessionJournal] = true
            }
        };

        // Act
        var reply = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "Synthetic private prompt.")], options);

        // Assert
        Assert.Equal("Done counting.", reply.Text);
        Assert.Equal(1, test.Runs);
        Assert.Empty(test.Store.Sessions);
        Assert.Empty(test.Store.Events);
    }

    [Fact]
    public async Task AFailedRunIsJournaledWithOnlyItsErrorCode()
    {
        // Arrange
        await using var test = new Harness(new CopilotServiceException(CopilotFailure.RateLimited,
            new InvalidOperationException($"Synthetic failure with {Secret}")));
        var job = test.Job();
        using var attempt = test.Journal.Begin(job.OwnerId, job.Id, job.Attempts);
        var agent = await test.Agents.CreateAsync(job.OwnerId, new AgentRequest("synthetic-agent", "Be brief."), default);

        // Act
        var failure = await Record.ExceptionAsync(() => agent.RunAsync("Synthetic prompt."));

        // Assert
        Assert.IsType<CopilotServiceException>(failure);
        Assert.Equal([CopilotSessionEventType.UserMessage, CopilotSessionEventType.RunFailed], test.Store.Events.Select(e => e.Type));
        Assert.Equal("""{"error":"rate_limited"}""", test.Store.Events[1].Payload.ToJsonString());
    }

    [Fact]
    public async Task AJournalWriteFailureStopsTheRunWithoutLoggingThePayload()
    {
        // Arrange
        var logger = Substitute.For<ILogger<CopilotSessionJournal>>();
        await using var test = new Harness(logger: logger);
        test.Store.FailAppends = true;
        var job = test.Job();
        using var attempt = test.Journal.Begin(job.OwnerId, job.Id, job.Attempts);
        var agent = await test.Agents.CreateAsync(job.OwnerId, new AgentRequest("synthetic-agent", "Be brief."), default);

        // Act
        var failure = await Record.ExceptionAsync(() => agent.RunAsync($"Prompt with {Secret}"));

        // Assert
        Assert.Equal("copilot_session_unsaved", Assert.IsType<JobFailedException>(failure).ErrorCode);
        Assert.Equal((1, 0), (test.Created, test.Runs));
        var logged = logger.ReceivedCalls().SelectMany(call => call.GetArguments()).Select(argument => argument?.ToString() ?? "");
        Assert.DoesNotContain(logged, text => text.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARefusedAppendStopsTheRun()
    {
        // Arrange
        await using var test = new Harness();
        test.Store.RefuseAppends = true;
        var job = test.Job();
        using var attempt = test.Journal.Begin(job.OwnerId, job.Id, job.Attempts);
        var agent = await test.Agents.CreateAsync(job.OwnerId, new AgentRequest("synthetic-agent", "Be brief."), default);

        // Act
        var failure = await Record.ExceptionAsync(() => agent.RunAsync("Synthetic prompt."));

        // Assert
        Assert.Equal("copilot_session_unsaved", Assert.IsType<JobFailedException>(failure).ErrorCode);
        Assert.Equal(0, test.Runs);
    }

    [Fact]
    public async Task TheWorkerJournalsTheHandlersSessionsUnderTheJobAttempt()
    {
        // Arrange
        await using var test = new Harness();
        var job = test.Job();
        var queue = Substitute.For<IJobLeaseStore>();
        var claims = Substitute.For<IJobClaimStore>();
        claims.ClaimAsync(default).Returns(job);
        var handler = Substitute.For<IJobHandler<DashboardJobPayload>>();
        handler.RunAsync(Arg.Any<DashboardJobPayload>(), Arg.Any<JobContext>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var execution = call.ArgAt<JobContext>(1);
                var agent = await test.Agents.CreateAsync(execution.User.Id, new AgentRequest("synthetic-agent", "Be brief."), default);
                await agent.RunAsync("Synthetic prompt.");
                return new JobOutcome(Done, "Done.");
            });
        var registrations = new ServiceCollection().AddScoped(_ => handler).AddSingleton(queue).AddSingleton(claims)
            .AddJob<DashboardJobPayload, IJobHandler<DashboardJobPayload>>(job.Kind);
        // The worker opens each job's user through the user features.
        registrations.AddTayOsUserHost().AddLogging().TryAddSingleton(TimeProvider.System);
        registrations.AddTaylorOsExecutionScopes();
        await using var services = registrations.BuildServiceProvider(validateScopes: true);
        var cycle = new JobDispatchCycle(new JobSignals(), services.GetRequiredService<IOwnerScopeFactory>(),
            [JobRegistration.For<DashboardJobPayload>(job.Kind)], Options.Create(new JobRunnerOptions()),
            NullLogger<JobDispatchCycle>.Instance, new FakeTimeProvider(), copilotSessions: test.Journal);

        // Act
        var ran = await cycle.RunOnceAsync(default);

        // Assert
        Assert.True(ran);
        var session = Assert.Single(test.Store.Sessions);
        Assert.Equal((job.OwnerId, job.Id, job.Attempts), (session.OwnerId, session.JobId, session.Attempt));
        Assert.Equal(2, test.Store.Events.Count);
        Assert.Equal(0, test.OpenUsers);
        Assert.Null(CopilotSessionJournal.Active);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _services;

        public Harness(Exception? failure = null, ILogger<CopilotSessionJournal>? logger = null)
        {
            var services = new ServiceCollection()
                .AddSingleton<IAgentFactory>(new ScriptedFactory(this, failure))
                .AddSingleton<IOwnerScopeFactory>(new Users(this))
                .AddSingleton(logger ?? NullLogger<CopilotSessionJournal>.Instance)
                .AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>()
                .Configure<CopilotOptions>(options => options.Model = "synthetic-model");
            services.AddTayOsCopilotSessions();
            _services = services.BuildServiceProvider(validateScopes: true);
        }

        public FakeSessionStore Store { get; } = new();
        public int Created { get; set; }
        public int Runs { get; set; }
        public int OpenUsers { get; set; }
        public IAgentFactory Agents => _services.GetRequiredService<IAgentFactory>();
        public CopilotSessionJournal Journal => _services.GetRequiredService<CopilotSessionJournal>();

        public JobSnapshot Job()
        {
            var owner = Guid.NewGuid();
            return new()
            {
                Id = Guid.NewGuid(), OwnerId = owner, Kind = MailJobKinds.ClassifyMessages, Attempts = 2, ReplaySafe = true,
                Status = WorkItemStatus.Running, Payload = JsonSerializer.Serialize(new DashboardJobPayload("mail", "Review", null))
            };
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();
    }

    /// <summary>Opens each owner's user with the session store the AI owner link would add.</summary>
    private sealed class Users(Harness harness) : IOwnerScopeFactory
    {
        public ValueTask<IOpenTayOsUser> OpenUserAsync(Guid ownerId, CancellationToken ct)
        {
            harness.OpenUsers++;
            var features = new FeatureCollection();
            features.Set(harness.Store.For(ownerId));
            return ValueTask.FromResult<IOpenTayOsUser>(new OpenUser(harness, ownerId, features));
        }

        public ValueTask<AsyncServiceScope> CreateSystemScopeAsync() => throw new NotSupportedException();
    }

    private sealed record OpenUser(Harness Harness, Guid Id, IFeatureCollection Features) : IOpenTayOsUser
    {
        public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);

        public ValueTask DisposeAsync()
        {
            Harness.OpenUsers--;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Calls the request's first tool, if any, with a synthetic sender, then replies or fails as scripted.</summary>
    private sealed class ScriptedFactory(Harness harness, Exception? failure) : IAgentFactory
    {
        public ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken)
        {
            harness.Created++;
            return ValueTask.FromResult<AIAgent>(new FakeAIAgent(new Func<CancellationToken, Task<AgentResponse>>(async ct =>
            {
                harness.Runs++;
                if (failure is not null)
                {
                    throw failure;
                }

                if (request.Tools.Count > 0)
                {
                    await request.Tools[0].InvokeAsync(new AIFunctionArguments { ["sender"] = "news@example.test" }, ct);
                }

                return new AgentResponse(new ChatMessage(ChatRole.Assistant, "Done counting."));
            })));
        }
    }

    /// <summary>Records what each user's session store saves.</summary>
    internal sealed class FakeSessionStore
    {
        public List<CopilotSession> Sessions { get; } = [];
        public List<(Guid OwnerId, Guid SessionId, long Sequence, CopilotSessionEventType Type, JsonObject Payload)> Events { get; } = [];
        public bool FailAppends { get; set; }
        public bool RefuseAppends { get; set; }

        public ICopilotSessionStore For(Guid owner) => new Scoped(this, owner);

        private Task<Guid> StartAsync(Guid ownerId, Guid jobId, int attempt, string agent, string? model, CancellationToken ct)
        {
            var session = new CopilotSession
            {
                Id = Guid.NewGuid(), OwnerId = ownerId, JobId = jobId, Attempt = attempt, Agent = agent, Model = model
            };
            Sessions.Add(session);
            return Task.FromResult(session.Id);
        }

        private Task<bool> AppendAsync(Guid ownerId, Guid sessionId, long sequence, CopilotSessionEventType type, JsonObject payload)
        {
            if (FailAppends)
            {
                throw new InvalidOperationException("Synthetic schema failure.");
            }

            if (RefuseAppends)
            {
                return Task.FromResult(false);
            }

            Events.Add((ownerId, sessionId, sequence, type, CopilotSessionPayloads.Sanitize(type, payload)));
            return Task.FromResult(true);
        }

        private sealed class Scoped(FakeSessionStore log, Guid owner) : ICopilotSessionStore
        {
            public Task<Guid> StartAsync(Guid jobId, int attempt, string agent, string? model, CancellationToken ct) =>
                log.StartAsync(owner, jobId, attempt, agent, model, ct);

            public Task<bool> AppendAsync(Guid sessionId, long sequence, CopilotSessionEventType type, JsonObject payload,
                CancellationToken ct) => log.AppendAsync(owner, sessionId, sequence, type, payload);

            public Task<IReadOnlyList<CopilotSessionView>> ListAsync(int limit, CancellationToken ct) =>
                throw new NotSupportedException();

            public Task<CopilotSessionView?> GetAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

            public Task<IReadOnlyList<CopilotSessionEventView>> ReadEventsAsync(Guid sessionId, long afterSequence, int limit,
                CancellationToken ct) => throw new NotSupportedException();
        }
    }
}
