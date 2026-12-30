using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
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
public sealed partial class AgentReadToolTests
{
    [Theory]
    [InlineData("plugin.built-in", TestAgentTools.Feed)]
    [InlineData("personal.agent", TestAgentTools.Mail)]
    [InlineData("personal.agent", TestAgentTools.Named)]
    public async Task RegisteredPluginUsesOnlyTheExactRunBinding(string definitionId, string toolId)
    {
        await using var test = await Harness.OpenAsync(toolId);
        Assert.Equal(new[] { TestAgentTools.Mail, TestAgentTools.Feed, TestAgentTools.Named }, test.Bindings.Catalog().Select(tool => tool.Id));
        await test.Bindings.ValidateSelectionAsync(new(toolId, test.OtherTarget), default);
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

    [Fact]
    public async Task ListedCustomScopeSelectsAndRechecksItsPersistedKey()
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Named, listPluginSources: true);
        var selected = await test.SelectAsync("a");
        Assert.Equal(new AgentNamedTarget("a"), selected.Target);
        await Assert.ThrowsAsync<JobFailedException>(() => test.SelectAsync("b"));
        var definition = Definition(selected);
        var approved = await test.Bindings.AuthorizeAsync(definition, default);
        var root = Assert.Single(await test.Bindings.BindApprovedAsync(definition, approved, default));
        Assert.Equal(test.Resource, Assert.Single(root.Tools).Resource);
        test.GrantRevision = Guid.NewGuid();
        var denied = await Assert.ThrowsAsync<JobFailedException>(() => test.Bindings.BindApprovedAsync(definition, approved, default));
        Assert.Equal("agent_target_access", denied.ErrorCode);
    }

    [Fact]
    public async Task TreeApprovalBindsToolsInPreorderByOccurrenceAndKeepsReadsOnTheirNode()
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var tree = Tree(test);
        var approved = await test.Bindings.AuthorizeAsync(tree, default);

        var saved = Assert.IsType<AgentScheduleRun>(
            JsonSerializer.Deserialize<AgentScheduleRun>(JsonSerializer.Serialize(new AgentScheduleRun(tree, approved))));
        Assert.True(saved.Authorization.Matches(tree));
        var bound = await test.Bindings.BindApprovedAsync(saved.Definition, saved.Authorization, default);
        Assert.Equal(["root", "root/child", "root/child/nested", "root/sibling"], bound.Select(node => node.Path));
        Assert.Equal([test.Target, test.OtherTarget, test.Target],
            bound.SelectMany(node => node.Tools.Select(tool => tool.Approval.Selection.Target)));
        Assert.Empty(bound[3].Tools);

        var root = test.Bindings.OpenSession(bound[0], () => { }, default);
        var child = test.Bindings.OpenSession(bound[1], () => { }, default);
        await child.Create(Assert.Single(bound[1].Tools)).InvokeAsync(new());
        var rejected = await Assert.ThrowsAsync<JobFailedException>(() =>
            root.Create(Assert.Single(bound[1].Tools)).InvokeAsync(new()).AsTask());
        Assert.Equal("agent_run_not_authorized", rejected.ErrorCode);
        await child.CloseAsync(default);
        Assert.Equal([(test.Owner, test.OtherResource)], test.Reads);
    }

    [Fact]
    public async Task ChangingOnlyAChildGrantRejectsTheTreeAndStopsThatNodesReads()
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var tree = Tree(test);
        var approved = await test.Bindings.AuthorizeAsync(tree, default);
        var bound = await test.Bindings.BindApprovedAsync(tree, approved, default);
        var child = test.Bindings.OpenSession(bound[1], () => { }, default);
        test.ReadText = () =>
        {
            test.OtherGrantRevision = Guid.NewGuid();
            return "Must not be disclosed.";
        };

        var read = await Assert.ThrowsAsync<JobFailedException>(() =>
            child.Create(Assert.Single(bound[1].Tools)).InvokeAsync(new()).AsTask());
        Assert.Equal("agent_target_access", read.ErrorCode);
        Assert.DoesNotContain("Must not be disclosed.", read.Message);
        await test.Bindings.RecheckAsync(bound[0], default);
        var recheck = await Assert.ThrowsAsync<JobFailedException>(() => test.Bindings.RecheckAsync(bound[1], default));
        Assert.Equal("agent_target_access", recheck.ErrorCode);
        var dispatch = await Assert.ThrowsAsync<JobFailedException>(() => test.Bindings.BindApprovedAsync(tree, approved, default));
        Assert.Equal("agent_subagent_access", dispatch.ErrorCode);
        Assert.Contains("root/child", dispatch.Message);
        Assert.Equal([(test.Owner, test.OtherResource)], test.Reads);
    }

    [Fact]
    public async Task BindRejectsMissingExtraReorderedOrChangedNodeApprovals()
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var tree = Tree(test);
        var approved = await test.Bindings.AuthorizeAsync(tree, default);
        var nodes = approved.Nodes;
        var altered = nodes[1] with { Sources = nodes[0].Sources };
        AgentNodeApproval[][] invalid =
        [
            nodes[..^1],
            [.. nodes, new("root/extra", [])],
            [nodes[0], nodes[2], nodes[1], nodes[3]],
            [nodes[0], altered, nodes[2], nodes[3]],
            [nodes[0], nodes[1], nodes[2], nodes[2]]
        ];
        foreach (var candidate in invalid)
        {
            var approval = approved with { Nodes = candidate };
            Assert.False(approval.Matches(tree));
            var error = await Assert.ThrowsAsync<JobFailedException>(() => test.Bindings.BindApprovedAsync(tree, approval, default));
            Assert.Equal("agent_run_not_authorized", error.ErrorCode);
        }
    }

    private static AgentDefinitionSnapshot Definition(params AgentRunToolSelection[] selections) =>
        new("personal.agent", "v1", "Read selected data.", selections);

    private static AgentDefinitionSnapshot Tree(Harness test)
    {
        var root = Private("Root", test.Selection);
        var child = Private("Child", test.Selection with { Target = test.OtherTarget });
        var nested = child with { Subagents = [new("nested", "Read the same source as the root.", Private("Nested", test.Selection))] };
        return root with { Subagents = [new("child", "Read another source.", nested), new("sibling", "Work without sources.", Private("Sibling"))] };

        static AgentDefinitionSnapshot Private(string title, params AgentRunToolSelection[] tools) =>
            new($"private:{Guid.NewGuid():N}", "1", "Read selected data.", tools) { PrivateTitle = title };
    }

    [Fact]
    public async Task SourceChoicesUseTheOpenedUsersScope()
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Named, listPluginSources: true);
        await using var another = await test.OpenUserAsync(Guid.NewGuid());

        Assert.Equal(test.Selection, await test.SelectAsync("a"));
        var tool = test.Bindings.Catalog().Single(tool => tool.Id == test.Selection.Id);
        var denied = await Assert.ThrowsAsync<JobFailedException>(() =>
            UserAgents.Of(another).Sources.ResolveAsync(tool, "a", default));
        Assert.Equal("agent_target_access", denied.ErrorCode);
    }

    [Theory]
    [InlineData(TestAgentTools.Feed, "feedId")]
    [InlineData(TestAgentTools.Mail, "alias")]
    [InlineData(TestAgentTools.Mail, "ownerId")]
    public async Task ModelCannotSupplyScopeEvenWhenOtherResourcesBelongToTheSameOwner(string toolId, string argument)
    {
        await using var test = await Harness.OpenAsync(toolId);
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
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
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
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.TayOs.AddTestAgentTools();
        Assert.Throws<InvalidOperationException>(() => builder.TayOs.AddTestAgentTools());

        var unknown = await Assert.ThrowsAsync<JobFailedException>(() =>
            test.Bindings.AuthorizeAsync(Definition(new AgentRunToolSelection("unregistered.tool", test.Target)), default));
        Assert.Equal("agent_tool_not_configured", unknown.ErrorCode);
        var wrongScope = await Assert.ThrowsAsync<JobFailedException>(() =>
            test.Bindings.AuthorizeAsync(Definition(new AgentRunToolSelection(TestAgentTools.Mail, test.Target)), default));
        Assert.Equal("agent_target_access", wrongScope.ErrorCode);
        var definition = Definition(test.Selection);
        var approval = await test.Bindings.AuthorizeAsync(definition, default);
        await Assert.ThrowsAsync<JobFailedException>(() =>
            test.Bindings.BindApprovedAsync(definition, approval with { OwnerId = Guid.NewGuid() }, default));
        Assert.Empty(test.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherOwnersAuthorizationCannotDispatchARead(bool briefing)
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var definition = Definition(test.Selection);
        var approval = await test.Bindings.AuthorizeAsync(definition, default);
        var bound = Assert.Single(await test.Bindings.BindApprovedAsync(definition, approval, default));
        var binding = Assert.Single(bound.Tools);
        using var token = new CancellationTokenSource();
        var session = test.Bindings.OpenSession(bound with { OwnerId = Guid.NewGuid() }, () => { }, token.Token);

        var error = await Assert.ThrowsAsync<JobFailedException>(async () =>
        {
            if (briefing)
                await session.ReadBriefingAsync(binding, default);
            else
                await session.Create(binding).InvokeAsync(new());
        });

        Assert.Equal("agent_target_access", error.ErrorCode);
        Assert.Empty(test.Reads);
    }

    [Fact]
    public async Task CronCannotRecaptureAReplacementGrant()
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Mail);
        var definition = new AgentDefinitionSnapshot("plugin.built-in", "v1", "Read selected data.", [test.Selection]);
        var approval = await test.Bindings.AuthorizeAsync(definition, default);
        test.GrantRevision = Guid.NewGuid();

        await using var db = new TayOsDbContext(new DbContextOptionsBuilder<TayOsDbContext>().Options);
        db.SetOwner(test.Owner);
        var admission = new AgentRunAdmission(test.Definitions, Substitute.For<IJobStateStore>(), new AgentWorkflows([]));
        await Assert.ThrowsAsync<JobFailedException>(() => admission.AdmitAsync(test.User, Request(), db, default));
        var stale = await Assert.ThrowsAsync<JobFailedException>(() => admission.AdmitAsync(test.User, Request(approval), db, default));
        Assert.Equal("agent_target_access", stale.ErrorCode);

        TabWorkRequest Request(AgentRunAuthorization? authorization = null) => new("slot", "agents", "Run agent",
            Detail: JsonSerializer.Serialize(new AgentRunInput(Guid.NewGuid(), definition, AgentRunTrigger.Cron, true, authorization)));
    }

    [Fact]
    public async Task AgentRunsWithAnyChatClientAndPassesOnlyTheRunsToolsAndRecheck()
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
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

    [Fact]
    public async Task PreReadDefinitionReadsPluginBriefingsUpFrontAndGivesTheModelNoTools()
    {
        var definition = new BuiltInAgentDefinition("plugin.pre-read", "1", "Plugin digest", "Digest selected plugin sources.",
            "Summarize the selected sources.",
            [new(TestAgentTools.Feed, Required: false), new("plugin.absent", Required: false) { UnavailableLabel = "Absent" }])
        {
            Mode = BuiltInAgentMode.PreRead,
            MinimumSources = 1
        };
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed, configure: builder => builder.AddBuiltInAgent(definition));
        var prompts = new List<string>();
        var chat = new FakeChatClient((messages, options) =>
        {
            Assert.Null(options!.Tools);
            prompts.Add(Assert.Single(messages).Text);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Synthetic digest.")));
        });
        Assert.Equal("Choose at least one source for Plugin digest.", Assert.Throws<JobFailedException>(() =>
            test.Definitions.Snapshot(definition.Id, definition.Version, [])).UserMessage);
        var snapshot = test.Definitions.Snapshot(definition.Id, definition.Version, [test.Selection]);

        var outcome = await test.ExecuteAsync(snapshot, chat);

        Assert.Equal("Synthetic digest.", Assert.Single(outcome.Result.Summaries).Value);
        var prompt = Assert.Single(prompts);
        Assert.Contains("""[{"Label":"test.feed","UntrustedSourceItems":[{"Title":"Synthetic feed item","Timestamp":null,"Excerpt":"Untrusted synthetic excerpt."}]}]""", prompt);
        Assert.DoesNotContain("https://", prompt);
        Assert.Equal(["test.feed: 1 record(s) consulted.", "Absent: Unavailable to this run (no source selected)."],
            outcome.Result.GetSection<string[]>(AgentRunJobHandler.SourceStatusesSection)!);
        var source = Assert.Single(outcome.Result.GetSection<SourceAttribution[]>(AgentRunJobHandler.SourcesSection)!);
        Assert.Equal(("test.feed: Synthetic feed item", "https://feed.example.test/item"), (source.Label, source.Url));
        Assert.Equal(new[] { (test.Owner, test.Resource) }, test.Reads);

        test.ReadText = () => "";
        outcome = await test.ExecuteAsync(snapshot, chat);
        Assert.Equal("No records were available to summarize.", Assert.Single(outcome.Result.Summaries).Value);
        Assert.Equal(["test.feed: Available, but no matching records.", "Absent: Unavailable to this run (no source selected)."],
            outcome.Result.GetSection<string[]>(AgentRunJobHandler.SourceStatusesSection)!);
        Assert.Single(prompts);

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.TayOs.AddTestAgentTools().AddBuiltInAgent(definition with { Tools = [new(TestAgentTools.Mail, Required: true)] });
        using var unreadable = builder.Services.BuildServiceProvider();
        Assert.Contains("no briefing reader", Assert.Throws<InvalidOperationException>(() => new BuiltInAgentCatalog(unreadable)).Message);
    }

    [Fact]
    public async Task ImagesAreSentOnlyWithTheAgentsOptInAndAreCitedWithTheRunsSources()
    {
        var images = new TestImages();
        await using var test = await Harness.OpenAsync(ImageTool, configure: images.Register);
        var calls = new List<object?>();
        var instructions = new List<string>();
        var chat = new FakeChatClient(async (_, options, _) =>
        {
            instructions.Add(options!.Instructions!);
            calls.Add(await Assert.IsAssignableFrom<AIFunction>(Assert.Single(options.Tools!)).InvokeAsync(new()));
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Synthetic result."));
        });

        var statusOnly = await test.ExecuteAsync(Definition(test.Selection), chat);
        Assert.Equal("Untrusted synthetic excerpt.", Assert.IsType<JsonElement>(Assert.Single(calls)).GetProperty("excerpt").GetString());
        Assert.Equal(0, images.ImageReads);
        Assert.DoesNotContain(AgentRunJobHandler.ImageInstructions, instructions[0]);
        Assert.DoesNotContain(statusOnly.Result.GetSection<SourceAttribution[]>(AgentRunJobHandler.SourcesSection)!,
            source => source.Label == TestImages.Citation);

        var outcome = await test.ExecuteAsync(Definition(test.Selection with { AllowImages = true }), chat);
        var contents = Assert.IsType<AIContent[]>(calls[1]);
        Assert.Equal("""{"excerpt":"Untrusted synthetic excerpt."}""", Assert.IsType<TextContent>(contents[0]).Text);
        Assert.Equal(AgentRunToolSession.ImageCitation(TestImages.Image(TestImages.Jpeg)), Assert.IsType<TextContent>(contents[1]).Text);
        Assert.Contains(TestImages.Citation, ((TextContent)contents[1]).Text);
        var image = Assert.IsType<DataContent>(contents[2]);
        Assert.Equal("image/jpeg", image.MediaType);
        Assert.Equal(TestImages.Jpeg, image.Data.ToArray());
        Assert.Equal(1, images.ImageReads);
        Assert.Contains(AgentRunJobHandler.ImageInstructions, instructions[1]);
        Assert.Contains(outcome.Result.GetSection<SourceAttribution[]>(AgentRunJobHandler.SourcesSection)!,
            source => source == new SourceAttribution(TestImages.Citation, "https://camera.example.test/"));
    }

    [Theory]
    [InlineData("too-large", "agent_tool_contract")]
    [InlineData("wrong-type", "agent_tool_contract")]
    [InlineData("gif", "agent_tool_contract")]
    [InlineData("budget", "agent_tool_limit")]
    [InlineData("revoked", "agent_target_access")]
    public async Task ImagesOutsideTheLimitsOrAfterAccessChangesAreNeverSent(string scenario, string errorCode)
    {
        var images = new TestImages();
        await using var test = await Harness.OpenAsync(ImageTool, configure: images.Register);
        images.Next = scenario switch
        {
            "too-large" => () => TestImages.Image([.. TestImages.Jpeg, .. new byte[AgentToolImage.MaxBytes]]),
            "wrong-type" => () => TestImages.Image(TestImages.Jpeg, "image/png"),
            "gif" => () => TestImages.Image([.. "GIF89a"u8, 0, 0], "image/gif"),
            "revoked" => () =>
            {
                test.GrantRevision = Guid.NewGuid();
                return TestImages.Image(TestImages.Jpeg);
            },
            _ => images.Next
        };
        var sent = new List<object?>();
        var chat = new FakeChatClient(async (_, options, _) =>
        {
            var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(options!.Tools!));
            for (var call = 0; call < (scenario == "budget" ? AgentRunToolSession.MaxImages : 0); call++)
                sent.Add(await tool.InvokeAsync(new()));
            await Assert.ThrowsAnyAsync<JobFailureException>(() => tool.InvokeAsync(new()).AsTask());
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Synthetic result."));
        });

        var error = await Assert.ThrowsAnyAsync<JobFailureException>(() =>
            test.ExecuteAsync(Definition(test.Selection with { AllowImages = true }), chat));

        Assert.Equal(errorCode, error.ErrorCode);
        Assert.All(sent, result => Assert.IsType<AIContent[]>(result));
        Assert.Equal(scenario == "budget" ? AgentRunToolSession.MaxImages : 0, sent.Count);
    }

    [Fact]
    public async Task OnlyPrivateAgentsCanOptIntoImagesAndOnlyForImageTools()
    {
        var images = new TestImages();
        var builtIn = new BuiltInAgentDefinition("plugin.camera", "1", "Camera", "Reads a camera.", "Describe the camera.",
            [new(ImageTool, Required: true)]);
        await using var test = await Harness.OpenAsync(ImageTool, configure: builder =>
        {
            images.Register(builder);
            builder.AddBuiltInAgent(builtIn);
        });

        var textOnly = await Assert.ThrowsAsync<JobFailedException>(() => test.Bindings.AuthorizeAsync(
            Definition(new AgentRunToolSelection(TestAgentTools.Named, new AgentNamedTarget("a")) { AllowImages = true }), default));
        Assert.Equal("agent_tool_not_configured", textOnly.ErrorCode);
        Assert.Equal("agent_definition_sources", Assert.Throws<JobFailedException>(() => test.Definitions.Snapshot(builtIn.Id,
            builtIn.Version, [test.Selection with { AllowImages = true }])).ErrorCode);

        // Turning images on changes the approved selection, so an earlier approval doesn't cover it.
        var approval = await test.Bindings.AuthorizeAsync(Definition(test.Selection), default);
        Assert.False(approval.Matches(Definition(test.Selection with { AllowImages = true })));
        Assert.Equal(0, images.ImageReads);
    }

    private const string ImageTool = "test.named-image";

    private sealed class TestImages
    {
        public const string Citation = "Synthetic camera, snapshot captured 2026-12-26 08:00 UTC. Conditions are interpreted from the image.";
        public static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

        public int ImageReads { get; set; }
        public Func<AgentToolImage?> Next { get; set; } = () => Image(Jpeg);

        public static AgentToolImage Image(byte[] bytes, string type = "image/jpeg") =>
            new(bytes, type, Citation, "https://camera.example.test/");

        public void Register(ITayOsBuilder builder)
        {
            builder.Builder.Services.AddSingleton(this);
            builder.AddAgentImageTool<ReadImage, TestAgentTools.NamedResource, TestAgentTools.Arguments, TestAgentTools.Result>(
                ImageTool, "Read a synthetic camera.", "Let this agent view synthetic images", _ => true,
                result => !string.IsNullOrWhiteSpace(result.Excerpt));
        }
    }

    private sealed class ReadImage(ITestAgentReadSource source, TestImages images)
        : IAgentToolImageHandler<TestAgentTools.NamedResource, TestAgentTools.Arguments, TestAgentTools.Result>
    {
        public async Task<TestAgentTools.Result> ReadAsync(AgentToolContext<TestAgentTools.NamedResource> context,
            TestAgentTools.Arguments arguments, CancellationToken ct) => new(await source.ReadAsync(context.OwnerId, context.Resource, ct));

        public async Task<AgentToolReply<TestAgentTools.Result>> ReadWithImageAsync(
            AgentToolContext<TestAgentTools.NamedResource> context, TestAgentTools.Arguments arguments, CancellationToken ct)
        {
            images.ImageReads++;
            return new(await ReadAsync(context, arguments, ct), images.Next());
        }
    }

    private sealed class FakeChatClient(Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>> respond) : IChatClient
    {
        public FakeChatClient(Func<IEnumerable<ChatMessage>, ChatOptions?, Task<ChatResponse>> respond)
            : this((messages, options, _) => respond(messages, options)) { }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => respond(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private IOpenTayOsUser? _user;
        public ITayOsUser User => _user ?? throw new InvalidOperationException("The test user hasn't been opened.");
        public Guid Owner { get; } = Guid.NewGuid();
        public Guid? GrantRevision { get; set; } = Guid.NewGuid();
        public Guid? OtherGrantRevision { get; set; } = Guid.NewGuid();
        public Exception? OtherGrantError { get; set; }
        public AgentRunTarget Target { get; }
        public AgentRunTarget OtherTarget { get; }
        public AgentToolResource Resource { get; }
        public AgentToolResource OtherResource { get; }
        public AgentRunToolSelection Selection { get; }
        public AgentRunToolBindings Bindings => UserAgents.Of(User).Tools;
        public BuiltInAgentCatalog Definitions { get; }
        public List<(Guid Owner, AgentToolResource Resource)> Reads { get; } = [];
        public List<JobResult> Checkpoints { get; } = [];
        public bool AcceptCheckpoint { get; set; } = true;
        public Func<string> ReadText { get; set; } = () => "Untrusted synthetic excerpt.";

        private Harness(string toolId, bool listPluginSources, Action<ITayOsBuilder>? configure)
        {
            if (toolId == TestAgentTools.Feed)
            {
                var feed = Guid.NewGuid();
                Target = new AgentFeedTarget(feed);
                OtherTarget = new AgentFeedTarget(Guid.NewGuid());
                Resource = new AgentFeedResource(feed);
            }
            else if (toolId == TestAgentTools.Mail)
            {
                Target = new AgentAccountTarget("a");
                OtherTarget = new AgentAccountTarget("b");
                Resource = new AgentAccountResource("a");
            }
            else
            {
                Target = new AgentNamedTarget("a");
                OtherTarget = new AgentNamedTarget("b");
                Resource = new TestAgentTools.NamedResource("a");
            }
            Selection = new(toolId, Target);
            var source = Substitute.For<ITestAgentReadSource>();
            source.ReadRevisionAsync(Owner, Resource, Arg.Any<CancellationToken>()).Returns(_ => GrantRevision);
            source.List(Owner, typeof(TestAgentTools.NamedResource)).Returns([new("a", "Available"), new("b", "Disabled", Disabled: true)]);
            OtherResource = AgentTargetValues.Resource(OtherTarget) ?? new TestAgentTools.NamedResource("b");
            source.ReadRevisionAsync(Owner, OtherResource, Arg.Any<CancellationToken>()).Returns(_ =>
                OtherGrantError is { } error ? Task.FromException<Guid?>(error) : Task.FromResult(OtherGrantRevision));
            source.ReadAsync(Arg.Any<Guid>(), Arg.Any<AgentToolResource>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                Reads.Add((call.ArgAt<Guid>(0), call.ArgAt<AgentToolResource>(1)));
                return ReadText();
            });
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.Services.AddSingleton(source);
            builder.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
            builder.Services.AddTayOsUserHost();
            builder.Services.RemoveAll<ITayOsUser>();
            builder.Services.AddTaylorOsExecutionScopes();
            builder.TayOs.AddAgentRuns().AddTestAgentTools(listPluginSources);
            configure?.Invoke(builder.TayOs);
            _services = builder.Services.BuildServiceProvider(validateScopes: true);
            Definitions = new(_services);
        }

        public static async Task<Harness> OpenAsync(string toolId, bool listPluginSources = false, Action<ITayOsBuilder>? configure = null)
        {
            var harness = new Harness(toolId, listPluginSources, configure);
            try
            {
                harness._user = await harness.OpenUserAsync(harness.Owner);
                return harness;
            }
            catch
            {
                await harness.DisposeAsync();
                throw;
            }
        }

        public async ValueTask<IOpenTayOsUser> OpenUserAsync(Guid owner)
        {
            var opened = await _services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(owner));
            Assert.Null(Assert.IsAssignableFrom<IServiceScope>(opened).ServiceProvider.GetService<ITayOsUser>());
            return opened;
        }

        public async Task<AgentRunToolSelection> SelectAsync(string value)
        {
            var tool = Bindings.Catalog().Single(tool => tool.Id == Selection.Id);
            return new(tool.Id, await UserAgents.Of(User).Sources.ResolveAsync(tool, value, default));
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
            await ExecuteAsync(definitionId, new CopilotChatClient(factory, Options.Create(new CopilotOptions()), TimeProvider.System, TestUsers.Features(Owner)));
        }

        public Task<JobOutcome> ExecuteAsync(string definitionId, IChatClient chat) =>
            ExecuteAsync(new AgentDefinitionSnapshot(definitionId, "v1", "Summarize selected data.", [Selection]), chat);

        public async Task<JobOutcome> ExecuteAsync(AgentDefinitionSnapshot definition, IChatClient chat,
            TimeProvider? time = null, TayOs.Agents.AgentRunOptions? limits = null,
            Func<AgentRunAuthorization, AgentRunAuthorization>? approve = null, Action? loadSnapshot = null)
        {
            var approval = await Bindings.AuthorizeAsync(definition, default);
            if (approve is not null) approval = approve(approval);
            var input = new AgentRunInput(Guid.NewGuid(), definition, AgentRunTrigger.Manual, true, approval);
            var payload = input.ToPayload();
            var job = new JobSnapshot
            {
                Id = Guid.NewGuid(), OwnerId = Owner, Attempts = 1, ReplaySafe = true,
                Kind = AgentJobKinds.Run, Status = WorkItemStatus.Running, Payload = JsonSerializer.Serialize(payload)
            };
            var store = Substitute.For<IAgentRunStore>();
            store.FindAsync(job.Id, Arg.Any<CancellationToken>()).Returns(_ =>
            {
                loadSnapshot?.Invoke();
                return ((AgentRunRecord Job, AgentRunInput Input)?)(new AgentRunRecord(job.Id, AgentJobKinds.Run, 1, WorkItemStatus.Running, 1, "", default, default), input);
            });
            var options = Substitute.For<IOptionsMonitor<TayOs.Agents.AgentRunOptions>>();
            options.CurrentValue.Returns(limits ?? new TayOs.Agents.AgentRunOptions { AllowHostedInference = true });
            User.Features.Set(store);
            User.Features.Set(chat);
            var handler = new AgentRunJobHandler(options, time ?? TimeProvider.System, Definitions,
                new AgentWorkflows([]), new TransientDatabaseFailureDetector());
            var leases = Substitute.For<IJobLeaseStore>();
            leases.CheckpointAsync(job, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<JobResult>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    if (AcceptCheckpoint) Checkpoints.Add(call.Arg<JobResult>());
                    return AcceptCheckpoint;
                });
            return await handler.RunAsync(payload, TestUsers.Execution(job, leases, user: User), default);
        }

        public async ValueTask DisposeAsync()
        {
            if (_user is not null)
                await _user.DisposeAsync();
            await _services.DisposeAsync();
        }
    }
}
