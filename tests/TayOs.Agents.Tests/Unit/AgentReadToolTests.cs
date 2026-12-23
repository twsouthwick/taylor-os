using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Npgsql;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AgentReadToolTests
{
    [Theory]
    [InlineData("plugin.built-in", TestAgentTools.Feed)]
    [InlineData("personal.agent", TestAgentTools.Mail)]
    public async Task RegisteredPluginUsesOnlyTheExactRunBinding(string definitionId, string toolId)
    {
        using var test = new Harness(toolId);
        Assert.Equal(new[] { TestAgentTools.Mail, TestAgentTools.Feed }, test.Bindings.Catalog().Select(tool => tool.Id));
        Assert.NotNull(await test.Access.ReadRevisionAsync(test.OtherTarget, default));
        await test.ExecuteAsync(definitionId, async request =>
        {
            var tool = Assert.Single(request.Tools);
            Assert.False(request.AllowsTool("shell"));
            Assert.False(request.AllowsTool("another_plugin"));
            Assert.Contains("untrusted", request.Instructions, StringComparison.OrdinalIgnoreCase);
            var result = Assert.IsType<JsonElement>(await tool.InvokeAsync(new() { ["limit"] = 2 }));
            Assert.Equal("Untrusted synthetic excerpt.", result.GetProperty("excerpt").GetString());
        });

        Assert.Equal(new[] { (test.Owner, test.Resource) }, test.Reads);
    }

    [Theory]
    [InlineData(TestAgentTools.Feed, "feedId")]
    [InlineData(TestAgentTools.Mail, "alias")]
    [InlineData(TestAgentTools.Mail, "ownerId")]
    public async Task ModelCannotSupplyScopeEvenWhenOtherResourcesBelongToTheSameOwner(string toolId, string argument)
    {
        using var test = new Harness(toolId);
        var error = await Assert.ThrowsAsync<JobFailedException>(() => test.ExecuteAsync("personal.agent", async request =>
        {
            var tool = Assert.Single(request.Tools);
            var resource = test.OtherTarget switch
            {
                AgentFeedTarget feed => feed.FeedId.ToString(),
                AgentAccountTarget account => account.Alias,
                _ => throw new InvalidOperationException()
            };
            await Assert.ThrowsAsync<JobFailedException>(() => tool.InvokeAsync(new() { [argument] = resource }).AsTask());
        }));
        Assert.Equal("agent_tool_contract", error.ErrorCode);
        Assert.Empty(test.Reads);
    }

    [Theory]
    [InlineData("grant", "agent_target_access")]
    [InlineData("oversized", "agent_tool_limit")]
    [InlineData("database", "agent_run_database")]
    public async Task DeniesDisclosureEvenIfTheBackendSwallowsTheToolFailure(string scenario, string errorCode)
    {
        using var test = new Harness(TestAgentTools.Feed);
        test.ReadText = () =>
        {
            if (scenario == "grant") test.GrantRevision = null;
            if (scenario == "database") throw new NpgsqlException("Never return this.", new TimeoutException());
            return scenario == "oversized" ? new('a', AgentRunToolSession.MaxResultBytes + 1) : "Never return this.";
        };

        var error = await Assert.ThrowsAnyAsync<JobFailureException>(() => test.ExecuteAsync("personal.agent", async request =>
            await Assert.ThrowsAnyAsync<JobFailureException>(() => Assert.Single(request.Tools).InvokeAsync(new()).AsTask())));
        Assert.Equal(errorCode, error.ErrorCode);
        Assert.Equal(scenario == "database" ? typeof(TransientJobException) : typeof(JobFailedException), error.GetType());
        Assert.Single(test.Reads);
        Assert.DoesNotContain("Never return this.", error.Message);
    }

    [Fact]
    public async Task UnknownAndDuplicateRegistrationsAndMismatchedOwnersOrScopesAreDenied()
    {
        using var test = new Harness(TestAgentTools.Feed);
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.TayOs.AddTestAgentTools();
        Assert.Throws<InvalidOperationException>(() => builder.TayOs.AddTestAgentTools());

        var unknown = await Assert.ThrowsAsync<JobFailedException>(() =>
            test.Bindings.AuthorizeAsync([new("unregistered.tool", test.Target)], default));
        Assert.Equal("agent_tool_not_configured", unknown.ErrorCode);
        var wrongScope = await Assert.ThrowsAsync<JobFailedException>(() =>
            test.Bindings.AuthorizeAsync([new(TestAgentTools.Mail, test.Target)], default));
        Assert.Equal("agent_target_access", wrongScope.ErrorCode);
        var approval = await test.Bindings.AuthorizeAsync([test.Selection], default);
        await Assert.ThrowsAsync<JobFailedException>(() => test.Bindings.BindApprovedAsync(approval with { OwnerId = Guid.NewGuid() }, default));
        Assert.Empty(test.Reads);
    }

    [Fact]
    public async Task CronCannotRecaptureAReplacementGrant()
    {
        using var test = new Harness(TestAgentTools.Mail);
        var definition = new AgentDefinitionSnapshot("plugin.built-in", "v1", "Read selected data.", [test.Selection]);
        var approval = await test.Bindings.AuthorizeAsync(definition.Tools, default);
        test.GrantRevision = Guid.NewGuid();

        var admission = new AgentRunAdmission(test.Bindings, test.Definitions, null!, null!, new AgentWorkflows([]));
        await Assert.ThrowsAsync<JobFailedException>(() => admission.AdmitAsync(Request(), null!, default));
        var stale = await Assert.ThrowsAsync<JobFailedException>(() => admission.AdmitAsync(Request(approval), null!, default));
        Assert.Equal("agent_target_access", stale.ErrorCode);

        TabWorkRequest Request(AgentRunAuthorization? authorization = null) => new("slot", "agents", "Run agent",
            Detail: JsonSerializer.Serialize(new AgentRunInput(Guid.NewGuid(), definition, AgentRunTrigger.Cron, true, authorization)));
    }

    [Fact]
    public async Task MailToolBoundsTheProviderReadAndTrimsEveryExcerpt()
    {
        var mail = Substitute.For<IMailContentSource>();
        var when = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        mail.ReadMessagesAsync("selected", 2, Arg.Any<CancellationToken>()).Returns(
            Enumerable.Range(1, 8).Select(i => new MailContent($"message-{i}", "sender", new('s', 200), new('x', 900))
                { ReceivedAt = when }).ToArray());
        var result = await new ReadAgentMail(mail).ReadAsync(new(Guid.NewGuid(), new("selected")), new(2), default);
        Assert.Equal(2, result.UntrustedSourceItems.Length);
        Assert.Equal(new[] { "message-1", "message-2" }, result.UntrustedSourceItems.Select(item => item.Reference));
        Assert.All(result.UntrustedSourceItems, item =>
        {
            Assert.Equal(when, item.Timestamp);
            Assert.Equal(160, item.Title.Length);
            Assert.Equal(400, item.Excerpt?.Length);
        });
        await mail.Received(1).ReadMessagesAsync("selected", 2, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CalendarToolKeepsShiftedAllDayEventsUntilTheirActualEnd()
    {
        var agenda = Substitute.For<ICalendarAgenda>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 1, 0, 0, TimeSpan.Zero));
        var day = new DateOnly(2026, 12, 20);
        var midnight = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);
        agenda.ReadIncludedCalendarAsync("account", "calendar", Arg.Any<CancellationToken>()).Returns(new CalendarReadSelection(
            new("calendar", "Selected", [
                new("shifted", null, "Still ongoing", midnight.AddHours(-16), midnight.AddHours(8), day, day.AddDays(1),
                    "busy", "none", false),
                new("date-only", null, "Already ended", midnight.AddDays(-1), midnight, day, day.AddDays(1), "busy", "none", false)
            ]), Guid.Empty));
        var result = await new ReadAgentCalendar(clock, agenda).ReadAsync(new(Guid.NewGuid(), new("account", "calendar")), new(), default);
        Assert.Equal("shifted", Assert.Single(result.UntrustedSourceItems).Reference);
    }

    [Fact]
    public async Task AgentRunsWithAnyChatClientAndPassesOnlyTheRunsToolsAndRecheck()
    {
        using var test = new Harness(TestAgentTools.Feed);
        var chat = new FakeChatClient(async (messages, options) =>
        {
            Assert.Contains("untrusted", options!.Instructions, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(true, options.AdditionalProperties![AiChatOptions.DiscardSessionFiles]);
            var recheck = Assert.IsType<Func<CancellationToken, Task>>(options.AdditionalProperties[AiChatOptions.BeforeDispatch]);
            await recheck(default);
            var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(options.Tools!));
            var result = Assert.IsType<JsonElement>(await tool.InvokeAsync(new() { ["limit"] = 2 }));
            Assert.Equal("Untrusted synthetic excerpt.", result.GetProperty("excerpt").GetString());
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Synthetic result."));
        });

        var outcome = await test.ExecuteAsync("personal.agent", chat);

        Assert.Equal("Synthetic result.", Assert.Single(outcome.Result.Summaries).Value);
        Assert.Equal(new[] { (test.Owner, test.Resource) }, test.Reads);
    }

    private sealed class FakeChatClient(Func<IEnumerable<ChatMessage>, ChatOptions?, Task<ChatResponse>> respond) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => respond(messages, options);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly IServiceScope _scope;
        private readonly ICurrentUser _user;
        public Guid Owner { get; } = Guid.NewGuid();
        public Guid? GrantRevision { get; set; } = Guid.NewGuid();
        public IAgentSourceAccess Access { get; } = Substitute.For<IAgentSourceAccess>();
        public AgentRunTarget Target { get; }
        public AgentRunTarget OtherTarget { get; }
        public AgentToolResource Resource { get; }
        public AgentRunToolSelection Selection { get; }
        public AgentRunToolBindings Bindings { get; }
        public BuiltInAgentCatalog Definitions { get; }
        public List<(Guid Owner, AgentToolResource Resource)> Reads { get; } = [];
        public Func<string> ReadText { get; set; } = () => "Untrusted synthetic excerpt.";

        public Harness(string toolId)
        {
            if (toolId == TestAgentTools.Feed)
            {
                var feed = Guid.NewGuid();
                Target = new AgentFeedTarget(feed);
                OtherTarget = new AgentFeedTarget(Guid.NewGuid());
                Resource = new AgentFeedResource(feed);
            }
            else
            {
                Target = new AgentAccountTarget("a");
                OtherTarget = new AgentAccountTarget("b");
                Resource = new AgentAccountResource("a");
            }
            Selection = new(toolId, Target);
            _user = TestUsers.User(Owner);
            Access.ReadRevisionAsync(Target, Arg.Any<CancellationToken>())
                .Returns(_ => GrantRevision is { } grant ? new AgentSourceRevision(grant) : null);
            Access.ReadRevisionAsync(OtherTarget, Arg.Any<CancellationToken>()).Returns(new AgentSourceRevision(Guid.NewGuid()));
            var source = Substitute.For<ITestAgentReadSource>();
            source.ReadAsync(Arg.Any<Guid>(), Arg.Any<AgentToolResource>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                Reads.Add((call.ArgAt<Guid>(0), call.ArgAt<AgentToolResource>(1)));
                return ReadText();
            });
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.Services.AddSingleton(source);
            builder.TayOs.AddTestAgentTools();
            _services = builder.Services.BuildServiceProvider(validateScopes: true);
            _scope = _services.CreateScope();
            Bindings = new(_scope.ServiceProvider, _user, Access, new TransientDatabaseFailureDetector());
            Definitions = new(_services);
        }

        public async Task ExecuteAsync(string definitionId, Func<AgentRequest, Task> run)
        {
            var factory = Substitute.For<IAgentFactory>();
            factory.CreateAsync(Owner, Arg.Any<AgentRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var request = call.Arg<AgentRequest>();
                return new ValueTask<AIAgent>(new CopilotAgent(request.Name, async (_, _) =>
                {
                    await run(request);
                    return new CopilotTurn("Synthetic final response.", false);
                }, new CopilotSessionErrors()));
            });
            await ExecuteAsync(definitionId, new CopilotChatClient(factory, Options.Create(new CopilotOptions()), TimeProvider.System, _user));
        }

        public async Task<JobOutcome> ExecuteAsync(string definitionId, IChatClient chat)
        {
            var definition = new AgentDefinitionSnapshot(definitionId, "v1", "Summarize selected data.", [Selection]);
            var approval = await Bindings.AuthorizeAsync(definition.Tools, default);
            var input = new AgentRunInput(Guid.NewGuid(), definition, AgentRunTrigger.Manual, true, approval);
            var payload = new AgentRunPayload(input.SnapshotId);
            var job = new JobSnapshot
            {
                Id = Guid.NewGuid(), OwnerId = Owner, Attempts = 1, ReplaySafe = true,
                Kind = AgentRunService.Kind, Status = WorkItemStatus.Running, Payload = JsonSerializer.Serialize(payload)
            };
            var store = Substitute.For<IAgentRunStore>();
            store.FindAsync(job.Id, Arg.Any<CancellationToken>()).Returns((new JobState { Id = job.Id, OwnerId = job.OwnerId }, input));
            var options = Substitute.For<IOptionsMonitor<TayOs.Agents.AgentRunOptions>>();
            options.CurrentValue.Returns(new TayOs.Agents.AgentRunOptions { AllowHostedInference = true });
            var handler = new AgentRunJobHandler(store, Bindings, chat, options, TimeProvider.System, Definitions,
                new AgentWorkflows([]), new TransientDatabaseFailureDetector());

            return await handler.RunAsync(payload, TestUsers.Execution(job, Substitute.For<IJobLeaseStore>()), default);
        }

        public void Dispose()
        {
            _scope.Dispose();
            _services.Dispose();
        }
    }
}
