using TayOs.Models;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Testing.Fakes;
using TayOs.Testing.Plugin;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class PrivateAgentTests
{
    [Fact]
    public async Task CopyingABuiltInPreservesItsInstructionsAndToolChoicesWithoutGrantingImages()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var builtIn = AgentUnitHost.Agent with { Tools = [new(TestAgentTools.Feed, true), new(TestAgentTools.Mail, false)] };
        var test = new AgentUnitHost { BuiltIns = [builtIn], Sources = new TestSources(owner, feed) };
        await using var host = test.Build();
        await using var user = await host.OpenUserAsync(owner);
        await using var other = await host.OpenUserAsync();
        var agents = user.Agents.PrivateAgents;
        var tool = (await agents.LoadAsync(default)).Tools.Single(choice => choice.Id == TestAgentTools.Feed);
        var source = tool.Options.Single().Value;

        // Act
        var copy = await agents.PrepareCopyAsync(new(builtIn.Id, builtIn.Version,
            new Dictionary<string, string> { [tool.Id] = source }), default);

        // Assert
        Assert.Equal("Public feed", tool.Scope);
        Assert.Null(tool.ImageOptIn);
        Assert.Equal(builtIn.Instructions, copy.Instructions);
        Assert.Equal([new(TestAgentTools.Feed, true, source), new(TestAgentTools.Mail, false, null)], copy.Tools);
        Assert.All(copy.Tools, copied => Assert.False(copied.AllowImages));
        Assert.Empty((await other.Agents.PrivateAgents.LoadAsync(default)).Tools.Single(choice => choice.Id == tool.Id).Options);
    }

    [Theory]
    [InlineData("oversized")]
    [InlineData("unavailable")]
    [InlineData("image-on-text-tool")]
    public async Task APrivateDraftWithInvalidInstructionsOrToolAccessIsNotSaved(string scenario)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var test = new AgentUnitHost { Sources = new TestSources(owner, feed) };
        await using var host = test.Build();
        await using var user = await host.OpenUserAsync(owner);
        var draft = Draft("Mine") with
        {
            Instructions = scenario == "oversized" ? new('x', 16_001) : "Read the feed.",
            Tools = [new(TestAgentTools.Feed, true, (scenario == "unavailable" ? Guid.NewGuid() : feed.FeedId).ToString())
                { AllowImages = scenario == "image-on-text-tool" }]
        };

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.PrivateAgents.SaveAsync(draft, default));

        // Assert
        Assert.IsType<PrivateAgentException>(error);
        Assert.Empty((await user.Agents.PrivateAgents.LoadAsync(default)).Agents);
    }

    [Fact]
    public async Task RemovingAnUnselectedOptionalToolDoesNotMarkThePrivateAgentUnavailable()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed);
        var original = new AgentUnitHost { Sources = sources };
        await using var originalHost = original.Build();
        await using var user = await originalHost.OpenUserAsync(owner);
        await user.Agents.PrivateAgents.SaveAsync(Draft("Mine") with
        {
            Tools = [PrivateAgentRuns.Tool(TestAgentTools.Feed, feed), new(TestAgentTools.Mail, false, null)]
        }, default);
        var withoutMail = new AgentUnitHost
        {
            Sources = sources,
            PrivateAgents = original.PrivateAgents,
            Protection = original.Protection,
            ConfigureAgents = builder =>
            {
                var services = builder.Builder.Services;
                services.Remove(services.Single(service =>
                    service.ServiceType == typeof(AgentToolRegistration) && Equals(service.ServiceKey, TestAgentTools.Mail)));
            }
        };
        await using var restartedHost = withoutMail.Build();
        await using var reopened = await restartedHost.OpenUserAsync(owner);

        // Act
        var page = await reopened.Agents.PrivateAgents.LoadAsync(default);

        // Assert
        Assert.DoesNotContain(page.Tools, tool => tool.Id == TestAgentTools.Mail);
        Assert.Empty(Assert.Single(page.Agents).UnavailableTools);
    }

    [Fact]
    public async Task RevokingASelectedSourceMarksItsToolUnavailable()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed);
        await using var host = new AgentUnitHost { Sources = sources }.Build();
        await using var user = await host.OpenUserAsync(owner);
        var agents = user.Agents.PrivateAgents;
        await agents.SaveAsync(Draft("Mine") with { Tools = [PrivateAgentRuns.Tool(TestAgentTools.Feed, feed)] }, default);
        sources.Revision = null;

        // Act
        var page = await agents.LoadAsync(default);

        // Assert
        Assert.Equal([TestAgentTools.Feed], Assert.Single(page.Agents).UnavailableTools);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AQueuedPrivateRunUsesItsSavedRevision(bool queuedAfterEdit)
    {
        // Arrange
        var test = new AgentUnitHost();
        string? instructions = null;
        using var chat = new FakeChatClient((_, options, _) =>
        {
            instructions = options!.Instructions;
            return Task.FromResult(FakeChatClient.Reply("Saved revision result."));
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat);
        var saved = await PrivateAgentRuns.SaveAsync(user, "Mine", []);
        var queuedBeforeEdit = queuedAfterEdit ? Guid.Empty : await PrivateAgentRuns.StartAsync(test, host, user, jobs, saved);
        await user.Agents.PrivateAgents.SaveAsync(saved with { Title = "Edited", Instructions = "Revised instructions." }, default);
        var edited = (await user.Agents.PrivateAgents.LoadAsync(default)).Agents.Single().Draft;
        var run = queuedAfterEdit ? await PrivateAgentRuns.StartAsync(test, host, user, jobs, edited) : queuedBeforeEdit;

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal(WorkItemStatus.Completed, outcome.Status);
        Assert.EndsWith(queuedAfterEdit ? "Revised instructions." : saved.Instructions, instructions);
        var summary = (await user.Agents.History.ReadAsync(run, default))!.Run;
        Assert.Equal(queuedAfterEdit ? ("Edited", "2") : ("Mine", "1"), (summary.Definition, summary.Revision));
    }

    [Fact]
    public async Task SavingANewPrivateAgentListsItAtItsFirstRevisionAndPublishesTheChange()
    {
        // Arrange
        var store = new InMemoryPrivateAgentStore();
        await using var host = new AgentUnitHost { PrivateAgents = store }.Build();
        await using var user = await host.OpenUserAsync();

        // Act
        await user.Agents.PrivateAgents.SaveAsync(Draft("Mine"), default);

        // Assert
        var card = Assert.Single((await user.Agents.PrivateAgents.LoadAsync(default)).Agents);
        Assert.Equal((1, "Mine", "Read nothing.", false), (card.Draft.Revision, card.Draft.Title, card.Draft.Instructions, card.Archived));
        var (owner, row) = Assert.Single(store.Rows);
        Assert.Equal((user.Id, card.Draft.Id!.Value, 1), (owner, row.AgentId, row.Revision));
        Assert.DoesNotContain("Read nothing.", row.ProtectedConfiguration, StringComparison.Ordinal);
        Assert.Contains((user.Id, ChangeTopic.AgentDefinitions), host.Changes.Published);
    }

    [Fact]
    public async Task SavingAChangeAddsARevisionAndKeepsTheEarlierOne()
    {
        // Arrange
        var store = new InMemoryPrivateAgentStore();
        await using var host = new AgentUnitHost { PrivateAgents = store }.Build();
        await using var user = await host.OpenUserAsync();
        var saved = await SaveAsync(user, "Mine");

        // Act
        await user.Agents.PrivateAgents.SaveAsync(saved with { Title = "Renamed" }, default);

        // Assert
        var card = Assert.Single((await user.Agents.PrivateAgents.LoadAsync(default)).Agents);
        Assert.Equal((saved.Id, 2, "Renamed"), (card.Draft.Id, card.Draft.Revision, card.Draft.Title));
        Assert.Equal([1, 2], store.Rows.Select(entry => entry.Row.Revision));
    }

    [Fact]
    public async Task SavingFromAnOlderRevisionIsRejectedAsStale()
    {
        // Arrange
        var store = new InMemoryPrivateAgentStore();
        await using var host = new AgentUnitHost { PrivateAgents = store }.Build();
        await using var user = await host.OpenUserAsync();
        var saved = await SaveAsync(user, "Mine");
        await user.Agents.PrivateAgents.SaveAsync(saved with { Title = "Newer" }, default);

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.PrivateAgents.SaveAsync(saved with { Title = "Older" }, default));

        // Assert
        Assert.StartsWith("This agent changed since you opened it.", Assert.IsType<PrivateAgentException>(error).Message,
            StringComparison.Ordinal);
        Assert.Equal("Newer", Assert.Single((await user.Agents.PrivateAgents.LoadAsync(default)).Agents).Draft.Title);
    }

    [Fact]
    public async Task SavingAnInvalidNameSavesNothing()
    {
        // Arrange
        var store = new InMemoryPrivateAgentStore();
        await using var host = new AgentUnitHost { PrivateAgents = store }.Build();
        await using var user = await host.OpenUserAsync();

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.PrivateAgents.SaveAsync(Draft(" "), default));

        // Assert
        Assert.IsType<PrivateAgentException>(error);
        Assert.Empty(store.Rows);
        Assert.Empty(host.Changes.Published);
    }

    [Fact]
    public async Task AnotherOwnerCannotSeeChangeOrArchiveAPrivateAgent()
    {
        // Arrange
        var store = new InMemoryPrivateAgentStore();
        await using var host = new AgentUnitHost { PrivateAgents = store }.Build();
        await using var alice = await host.OpenUserAsync();
        await using var bob = await host.OpenUserAsync();
        var saved = await SaveAsync(alice, "Mine");

        // Act
        var errors = new[]
        {
            await Record.ExceptionAsync(() => bob.Agents.PrivateAgents.SaveAsync(saved with { Title = "Taken" }, default)),
            await Record.ExceptionAsync(() => bob.Agents.PrivateAgents.ArchiveAsync(saved.Id!.Value, saved.Revision!.Value, default))
        };

        // Assert
        Assert.All(errors, error => Assert.Equal("This private agent is unavailable or archived.",
            Assert.IsType<PrivateAgentException>(error).Message));
        Assert.Empty((await bob.Agents.PrivateAgents.LoadAsync(default)).Agents);
        var row = Assert.Single(store.Rows);
        Assert.Equal((alice.Id, 1, false), (row.OwnerId, row.Row.CurrentRevision, row.Row.Archived));
    }

    [Fact]
    public async Task ArchivingAPrivateAgentPausesItsSchedulesEvenIfTheRequestIsCancelledAfterTheArchive()
    {
        // Arrange
        var schedules = new InMemoryAgentScheduleStore();
        var agents = new AfterNextWrite(new InMemoryPrivateAgentStore());
        await using var host = new AgentUnitHost { Schedules = schedules, PrivateAgents = agents }.Build();
        await using var user = await host.OpenUserAsync();
        var saved = await SaveAsync(user, "Mine");
        var schedule = await EnableScheduleAsync(user, schedules, $"private:{saved.Id:N}");
        using var request = new CancellationTokenSource();
        agents.Then = () => request.CancelAsync();

        // Act
        await user.Agents.PrivateAgents.ArchiveAsync(saved.Id!.Value, saved.Revision!.Value, request.Token);

        // Assert
        Assert.True(request.IsCancellationRequested);
        Assert.True(Assert.Single((await user.Agents.PrivateAgents.LoadAsync(default)).Agents).Archived);
        var row = Assert.Single(schedules.Rows).Row;
        Assert.Equal((false, schedule.Revision + 1, (DateTimeOffset?)null), (row.Enabled, row.Revision, row.NextDueUtc));
        Assert.Equal(("agent_definition_unavailable", "Paused because the agent was archived."), (row.LastErrorCode, row.LastError));
        Assert.Equal("Mine (archived)", Assert.Single((await user.Agents.Schedules.LoadAsync(default)).Schedules).AgentTitle);
        Assert.Contains((user.Id, ChangeTopic.AgentSchedules), host.Changes.Published);
    }

    [Fact]
    public async Task ArchivingAPinnedSubagentPausesTheSchedulesOfAgentsThatUseIt()
    {
        // Arrange
        var schedules = new InMemoryAgentScheduleStore();
        await using var host = new AgentUnitHost { Schedules = schedules }.Build();
        await using var user = await host.OpenUserAsync();
        var helper = await SaveAsync(user, "Helper");
        await user.Agents.PrivateAgents.SaveAsync(Draft("Lead") with
        {
            Subagents = [new("helper", "Helps the lead.", $"private:{helper.Id:N}", "1")]
        }, default);
        var lead = (await user.Agents.PrivateAgents.LoadAsync(default)).Agents.Single(card => card.Draft.Title == "Lead").Draft;
        var schedule = await EnableScheduleAsync(user, schedules, $"private:{lead.Id:N}");

        // Act
        await user.Agents.PrivateAgents.ArchiveAsync(helper.Id!.Value, helper.Revision!.Value, default);

        // Assert
        var row = Assert.Single(schedules.Rows).Row;
        Assert.Equal((false, schedule.Revision + 1), (row.Enabled, row.Revision));
        Assert.StartsWith("Paused because a pinned subagent was archived.", row.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AScheduleRepairedAndEnabledAgainWhileAnArchiveFinishesStaysEnabled()
    {
        // Arrange
        var schedules = new InMemoryAgentScheduleStore();
        var agents = new AfterNextWrite(new InMemoryPrivateAgentStore());
        await using var host = new AgentUnitHost { Schedules = schedules, PrivateAgents = agents }.Build();
        await using var user = await host.OpenUserAsync();
        var helper = await SaveAsync(user, "Helper");
        await user.Agents.PrivateAgents.SaveAsync(Draft("Lead") with
        {
            Subagents = [new("helper", "Helps the lead.", $"private:{helper.Id:N}", "1")]
        }, default);
        var lead = (await user.Agents.PrivateAgents.LoadAsync(default)).Agents.Single(card => card.Draft.Title == "Lead").Draft;
        var schedule = await EnableScheduleAsync(user, schedules, $"private:{lead.Id:N}");
        // Once the archive commits, the owner removes the pin and enables the schedule again before its schedules pause.
        agents.Then = async () =>
        {
            await user.Agents.PrivateAgents.SaveAsync(lead with { Subagents = [] }, default);
            await user.Agents.Schedules.PauseAsync(schedule.Id, schedule.Revision, default);
            await user.Agents.Schedules.EnableAsync(schedule.Id, schedule.Revision + 1, approved: true, default);
        };

        // Act
        await user.Agents.PrivateAgents.ArchiveAsync(helper.Id!.Value, helper.Revision!.Value, default);

        // Assert
        var row = Assert.Single(schedules.Rows).Row;
        Assert.Equal((true, schedule.Revision + 2, (string?)null), (row.Enabled, row.Revision, row.LastError));
    }

    [Fact]
    public async Task ArchivingAnOlderRevisionKeepsTheAgentAndItsSchedules()
    {
        // Arrange
        var schedules = new InMemoryAgentScheduleStore();
        await using var host = new AgentUnitHost { Schedules = schedules }.Build();
        await using var user = await host.OpenUserAsync();
        var saved = await SaveAsync(user, "Mine");
        var schedule = await EnableScheduleAsync(user, schedules, $"private:{saved.Id:N}");
        await user.Agents.PrivateAgents.SaveAsync(saved with { Title = "Newer" }, default);

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.PrivateAgents.ArchiveAsync(saved.Id!.Value, 1, default));

        // Assert
        Assert.IsType<PrivateAgentException>(error);
        Assert.False(Assert.Single((await user.Agents.PrivateAgents.LoadAsync(default)).Agents).Archived);
        Assert.Equal(schedule, Assert.Single(schedules.Rows).Row);
    }

    [Fact]
    public async Task TheSchedulesPageListsActivePrivateAgentsAtTheirCurrentRevision()
    {
        // Arrange
        await using var host = new AgentUnitHost().Build();
        await using var user = await host.OpenUserAsync();
        var kept = await SaveAsync(user, "Kept");
        var archived = await SaveAsync(user, "Archived");
        await user.Agents.PrivateAgents.ArchiveAsync(archived.Id!.Value, archived.Revision!.Value, default);

        // Act
        var page = await user.Agents.Schedules.LoadAsync(default);

        // Assert
        var choice = Assert.Single(page.Agents, agent => agent.Key.StartsWith("private:", StringComparison.Ordinal));
        Assert.Equal(($"private:{kept.Id:N}", "Kept", "1"), (choice.Key, choice.Title, choice.Revision));
        Assert.Contains(page.Agents, agent => agent.Key == AgentUnitHost.AgentKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingABuiltInAgentsHiddenPreferenceOnlyAffectsThatOwner(bool hidden)
    {
        // Arrange
        await using var host = new AgentUnitHost().Build();
        await using var alice = await host.OpenUserAsync();
        await using var bob = await host.OpenUserAsync();
        if (!hidden)
        {
            await alice.Agents.BuiltIn.SetHiddenAsync(AgentUnitHost.Agent.Id, AgentUnitHost.Agent.Version, true, default);
        }

        // Act
        var error = await alice.Agents.BuiltIn.SetHiddenAsync(AgentUnitHost.Agent.Id, AgentUnitHost.Agent.Version, hidden, default);

        // Assert
        Assert.Null(error);
        Assert.Equal(hidden, Assert.Single((await alice.Agents.BuiltIn.LoadAsync(default)).Agents,
            agent => agent.Id == AgentUnitHost.Agent.Id).Hidden);
        Assert.DoesNotContain((await bob.Agents.BuiltIn.LoadAsync(default)).Agents, agent => agent.Hidden);
        Assert.Contains((alice.Id, ChangeTopic.AgentDefinitions), host.Changes.Published);
    }

    [Fact]
    public async Task APrivateAgentsCardOutputChoiceIsSavedWithEachRevision()
    {
        // Arrange
        await using var host = new AgentUnitHost().Build();
        await using var user = await host.OpenUserAsync();
        await user.Agents.PrivateAgents.SaveAsync(Draft("Cards") with { CardOutput = true }, default);
        var carded = Assert.Single((await user.Agents.PrivateAgents.LoadAsync(default)).Agents).Draft;

        // Act
        await user.Agents.PrivateAgents.SaveAsync(carded with { CardOutput = false }, default);

        // Assert
        var plain = Assert.Single((await user.Agents.PrivateAgents.LoadAsync(default)).Agents).Draft;
        Assert.Equal((1, true), (carded.Revision, carded.CardOutput));
        Assert.Equal((2, false), (plain.Revision, plain.CardOutput));
    }

    private static PrivateAgentDraft Draft(string title) => new(null, null, title, "Read nothing.", []);

    private static async Task<PrivateAgentDraft> SaveAsync(TayOsTestHost.OpenedUser user, string title)
    {
        await user.Agents.PrivateAgents.SaveAsync(Draft(title), default);
        return (await user.Agents.PrivateAgents.LoadAsync(default)).Agents.Single(card => card.Draft.Title == title).Draft;
    }

    private static async Task<AgentScheduleRow> EnableScheduleAsync(TayOsTestHost.OpenedUser user, InMemoryAgentScheduleStore store,
        string agentKey)
    {
        await user.Agents.Schedules.SaveAsync(new(null, null, agentKey, "*/5 * * * *", "UTC", new Dictionary<string, string>()), default);
        var saved = Assert.Single(store.Rows).Row;
        await user.Agents.Schedules.EnableAsync(saved.Id, saved.Revision, approved: true, default);
        var enabled = Assert.Single(store.Rows).Row;
        Assert.True(enabled.Enabled);
        return enabled;
    }

    /// <summary>Runs an action once the next write has committed, as if the owner acted right after it.</summary>
    private sealed class AfterNextWrite(IPrivateAgentStore inner) : IPrivateAgentStore
    {
        public Func<Task>? Then { get; set; }

        public Task<T> ReadAsync<T>(ITayOsUser user, Func<IPrivateAgentReader, CancellationToken, Task<T>> read,
            CancellationToken ct) => inner.ReadAsync(user, read, ct);

        public async Task WriteAsync(ITayOsUser user, Func<IPrivateAgentReader, CancellationToken, Task<PrivateAgentChange?>> change,
            CancellationToken ct)
        {
            await inner.WriteAsync(user, change, ct);
            if (Then is { } then)
            {
                Then = null;
                await then();
            }
        }
    }
}
