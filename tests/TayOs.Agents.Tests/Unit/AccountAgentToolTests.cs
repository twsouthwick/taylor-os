using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AccountAgentToolTests
{
    private const string Alias = "selected";
    private const string Tool = "test.account-feature";
    private const string ToolLabel = "Account items";
    private const string ScopeLabel = "Item source";
    private const string Missing = "Connect an account with read access to items.";
    private const string ItemsTool = "test.account-items";
    private const string Shared = "Garage door open";
    private const string Sensitive = "Alex is away";
    private static readonly BuiltInAgentDefinition Agent = new("test.account-source", "1", "Account reader",
        "Reads items from one account.", "Summarize selected items.", [new(Tool, true)]);
    private static readonly BuiltInAgentDefinition ItemsAgent = new("test.account-items", "1", "Item reader",
        "Reads listed items from one account.", "Summarize selected items.", [new(ItemsTool, true)]);
    private static readonly BuiltInAgentDefinition BriefingAgent = new("test.account-briefing", "1", "Item briefing",
        "Briefs listed items from one account.", "Summarize selected items.", [new(ItemsTool, false)])
    {
        Mode = BuiltInAgentMode.PreRead,
        MinimumSources = 1
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePickerListsOnlyAccountsWhoseCurrentGrantBindsTheFeature(bool hasEligibleAccount)
    {
        // Arrange
        var test = CreateHost();
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host);
        var (other, _) = await test.OpenAsync(host);
        var eligible = new Account(Alias, new Capability("Selected"));
        var stale = new Account("stale", new Capability("Previously granted"));
        var unsupported = new Account("unsupported");
        var foreign = new Account("foreign", new Capability("Another owner's item"));
        var revision = Guid.NewGuid();
        var grants = new InMemoryAccountGrants();
        grants.Set(eligible.Alias, revision, hasEligibleAccount ? eligible : new Account(eligible.Alias));
        grants.Set(stale.Alias, revision, new Account(stale.Alias));
        grants.Set(unsupported.Alias, revision, unsupported);
        var otherGrants = new InMemoryAccountGrants();
        otherGrants.Set(foreign.Alias, revision, foreign);
        AddAccounts(user, grants, eligible, stale, unsupported);
        AddAccounts(other, otherGrants, foreign);

        // Act
        var picker = await user.Agents.BuiltIn.LoadAsync(default);

        // Assert
        var source = Assert.Single(Assert.Single(picker.Agents, agent => agent.Id == Agent.Id).Sources);
        Assert.Equal(ToolLabel, source.Label);
        if (hasEligibleAccount)
        {
            var option = Assert.Single(source.Options);
            Assert.Equal((eligible.Alias, eligible.DisplayName, false), (option.Value, option.Label, option.Disabled));
            Assert.Null(source.EmptyHint);
        }
        else
        {
            Assert.Empty(source.Options);
            Assert.Equal(Missing, source.EmptyHint);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnApprovedRunRejectsARevokedFeatureOrChangedRevisionBeforeInference(bool revokeFeature)
    {
        // Arrange
        var test = CreateHost();
        var chat = new ScriptedChatClient("Must not run.");
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat);
        var feature = new Capability("Selected");
        var account = new Account(Alias, feature);
        var revision = Guid.NewGuid();
        var grants = new InMemoryAccountGrants();
        grants.Set(Alias, revision, account);
        AddAccounts(user, grants, account);
        var run = await StartAsync(user);
        grants.Set(Alias, revokeFeature ? revision : Guid.NewGuid(), revokeFeature ? new Account(Alias) : account);

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, "agent_target_access"), (outcome.Status, outcome.Error));
        Assert.Contains($"{ToolLabel}: {Missing}", outcome.Message, StringComparison.Ordinal);
        Assert.Empty(chat.Runs);
        Assert.Equal(0, feature.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHandlerReadsOnlyTheApprovedRevisionEvenIfTheAccountReconnectsAtRetrieval(bool reconnect)
    {
        // Arrange
        var test = CreateHost();
        var results = new List<JsonElement>();
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            var function = Assert.Single(options!.Tools!.OfType<AIFunction>());
            results.Add(Assert.IsType<JsonElement>(await function.InvokeAsync(new(), ct)));
            return FakeChatClient.Reply("Read complete.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat);
        var approved = new Capability("Approved item");
        var replacement = new Capability("Never approved");
        var account = new Account(Alias, approved);
        var revision = Guid.NewGuid();
        var state = new InMemoryAccountGrants();
        state.Set(Alias, revision, account);
        var grants = Substitute.For<IUserAccountGrants>();
        grants.ReadRevisionAsync<Capability>(Alias, Arg.Any<CancellationToken>())
            .Returns(call => state.ReadRevisionAsync<Capability>(Alias, call.Arg<CancellationToken>()));
        grants.BindAsync(Alias, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (reconnect)
                    state.Set(Alias, Guid.NewGuid(), new Account(Alias, replacement));
                return state.BindAsync(Alias, call.Arg<Guid>(), call.Arg<CancellationToken>());
            });
        AddAccounts(user, grants, account);
        var run = await StartAsync(user);

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        await grants.Received(1).BindAsync(Alias, revision, Arg.Any<CancellationToken>());
        Assert.Equal(0, replacement.Reads);
        if (reconnect)
        {
            Assert.Equal((WorkItemStatus.Failed, "agent_target_access"), (outcome.Status, outcome.Error));
            Assert.Contains($"{ToolLabel}: {Missing}", outcome.Message, StringComparison.Ordinal);
            Assert.Equal(0, approved.Reads);
            Assert.Empty(results);
        }
        else
        {
            Assert.Equal(WorkItemStatus.Completed, outcome.Status);
            Assert.Equal(1, approved.Reads);
            Assert.Equal("Approved item", Assert.Single(results).GetProperty("text").GetString());
        }
    }

    [Theory]
    [InlineData(ModelUse.Allowed, true)]
    [InlineData(ModelUse.OnlyWhenSelected, true)]
    [InlineData(ModelUse.Never, false)]
    public async Task ThePickerOffersAnAccountOnlyWhenItsDataMayReachTheModel(ModelUse model, bool listed)
    {
        // Arrange
        var test = CreateHost();
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host);
        var account = new Account(Alias, new Capability("Selected"));
        account.Restrict(new AccountDataUse(model));
        var grants = new InMemoryAccountGrants();
        grants.Set(Alias, Guid.NewGuid(), account);
        AddAccounts(user, grants, account);

        // Act
        var picker = await user.Agents.BuiltIn.LoadAsync(default);

        // Assert
        var source = Assert.Single(Assert.Single(picker.Agents, agent => agent.Id == Agent.Id).Sources);
        Assert.Equal(listed ? [Alias] : [], source.Options.Select(option => option.Value));
    }

    [Fact]
    public async Task AnApprovedRunStopsBeforeInferenceWhenItsAccountBecomesDisplayOnly()
    {
        // Arrange
        var test = CreateHost();
        var chat = new ScriptedChatClient("Must not run.");
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat);
        var feature = new Capability("Selected");
        var account = new Account(Alias, feature);
        var grants = new InMemoryAccountGrants();
        grants.Set(Alias, Guid.NewGuid(), account);
        AddAccounts(user, grants, account);
        var run = await StartAsync(user);
        account.Restrict(new AccountDataUse(ModelUse.Never));

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, "agent_target_access"), (outcome.Status, outcome.Error));
        Assert.Empty(chat.Runs);
        Assert.Equal(0, feature.Reads);
    }

    [Fact]
    public async Task ASensitiveItemInAToolResultNeverReachesTheModel()
    {
        // Arrange
        var test = CreateHost();
        var results = new List<JsonElement>();
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            var function = Assert.Single(options!.Tools!.OfType<AIFunction>());
            results.Add(Assert.IsType<JsonElement>(await function.InvokeAsync(new(), ct)));
            return FakeChatClient.Reply("Read complete.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat);
        AddSelectedAccount(user);
        var run = await StartAsync(user, ItemsAgent, ItemsTool);

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal(WorkItemStatus.Completed, outcome.Status);
        var sent = Assert.Single(results).GetRawText();
        Assert.Contains(Shared, sent, StringComparison.Ordinal);
        Assert.DoesNotContain(Sensitive, sent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APreReadLeavesSensitiveItemsOutOfThePromptAndTheRunsSources()
    {
        // Arrange
        var test = CreateHost();
        var chat = new ScriptedChatClient("Synthetic digest.");
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat);
        AddSelectedAccount(user);
        var run = await StartAsync(user, BriefingAgent, ItemsTool);

        // Act
        await jobs.RunAsync(run);

        // Assert
        var prompt = Assert.Single(Assert.Single(chat.Runs).Messages).Text;
        Assert.Contains(Shared, prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(Sensitive, prompt, StringComparison.Ordinal);
        var result = (await user.Agents.History.ReadAsync(run, default))!.Result!;
        Assert.Equal([$"{ToolLabel}: {Shared}"], result.Sources.Select(source => source.Label));
        Assert.Equal([$"{ToolLabel}: 1 record(s) consulted."], result.SourceStatuses);
    }

    private static AgentUnitHost CreateHost() => new()
    {
        BuiltIns = [Agent, ItemsAgent, BriefingAgent],
        ConfigureAgents = builder => builder
            .AddAgentTool<ReadItems, AgentAccountResource<Capability>, Arguments, Result>(
                Tool, "Read selected account items.", _ => true, result => result.Text.Length > 0)
            .AddAgentTool<ReadListedItems, AgentAccountResource<Capability>, Arguments, ItemsResult>(
                ItemsTool, "Read listed account items.", _ => true, result => result.Items.Length > 0,
                (handler, context, ct) => handler.ReadBriefingAsync(context, ct))
            .AddFeatureProvider<IUserFeatureContext, ScopeLink>()
    };

    private static async Task<Guid> StartAsync(ITayOsUser user, BuiltInAgentDefinition? agent = null, string tool = Tool)
    {
        agent ??= Agent;
        var start = await user.Agents.BuiltIn.StartAsync(agent.Id, agent.Version,
            new Dictionary<string, string> { [tool] = Alias }, true, default);
        Assert.Null(start.Error);
        return Assert.IsType<Guid>(start.RunId);
    }

    private static void AddSelectedAccount(ITayOsUser user)
    {
        var account = new Account(Alias, new Capability("Selected"));
        account.Restrict(new AccountDataUse(ModelUse.OnlyWhenSelected));
        var grants = new InMemoryAccountGrants();
        grants.Set(Alias, Guid.NewGuid(), account);
        AddAccounts(user, grants, account);
    }

    private static void AddAccounts(ITayOsUser user, IUserAccountGrants grants, params IConnectedAccount[] accounts)
    {
        user.Features.Set(grants);
        foreach (var account in accounts)
            user.Features.AddKeyed(account.Alias, account);
    }

    private sealed class ScopeLink : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.SetAccountAgentToolScope<Capability>(ToolLabel, ScopeLabel, Missing);
            return next();
        }
    }

    private sealed class Account(string alias, Capability? capability = null) : IConnectedAccount
    {
        public string Alias => alias;
        public string DisplayName => $"Account {alias}";
        public AccountProviderKind Provider { get; } = new("test", "Test");
        public IFeatureCollection Features { get; } = new FeatureCollection { [typeof(Capability)] = capability };
        public IChangeToken ChangeToken => NullChangeToken.Singleton;

        public void Restrict(AccountDataUse policy) => Features.Set(policy);
    }

    private sealed class Capability(string text)
    {
        public int Reads { get; private set; }

        public Result Read()
        {
            Reads++;
            return new(text);
        }
    }

    private sealed record Arguments;
    private sealed record Result(string Text);
    private sealed record Item(string Text, bool Sensitive);

    private sealed record ItemsResult(Item[] Items) : IModelSafeResult<ItemsResult>
    {
        public ItemsResult WithoutSensitiveItems() => new([.. Items.Where(item => !item.Sensitive)]);
    }

    private sealed class ReadListedItems : IAgentToolHandler<AgentAccountResource<Capability>, Arguments, ItemsResult>
    {
        public Task<ItemsResult> ReadAsync(AgentToolContext<AgentAccountResource<Capability>> context, Arguments arguments,
            CancellationToken ct) => context.ReadAccountFeatureAsync((_, _) =>
            Task.FromResult(new ItemsResult([new(Shared, false), new(Sensitive, true)])), ct);

        public Task<AgentReadItem[]> ReadBriefingAsync(AgentToolContext<AgentAccountResource<Capability>> context,
            CancellationToken ct) => context.ReadAccountFeatureAsync((_, _) => Task.FromResult<AgentReadItem[]>(
            [
                new(AgentExcerpts.Item("shared", Shared, null)),
                new(AgentExcerpts.Item("sensitive", Sensitive, null)) { Sensitive = true }
            ]), ct);
    }

    private sealed class ReadItems : IAgentToolHandler<AgentAccountResource<Capability>, Arguments, Result>
    {
        public Task<Result> ReadAsync(AgentToolContext<AgentAccountResource<Capability>> context, Arguments arguments,
            CancellationToken ct) => context.ReadAccountFeatureAsync((feature, _) => Task.FromResult(feature.Read()), ct);
    }
}
