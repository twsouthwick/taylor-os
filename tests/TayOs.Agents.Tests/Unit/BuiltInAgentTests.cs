using System.Globalization;
using Microsoft.Extensions.Hosting;
using TayOs.Services.Agents;
using TayOs.Testing.Fakes;
using TayOs.Testing.Plugin;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class BuiltInAgentTests
{
    private const string DailyBriefingId = "tayos.daily-briefing";
    private static readonly BuiltInAgentDefinition Brief = new("plugin.brief", "1", "Brief", "Summarize selected sources.",
        "Write a briefing.", [new(TestAgentTools.Feed, true), new(TestAgentTools.Mail, false)]);

    [Fact]
    public void RegisteringTheSameBuiltInVersionTwiceIsRejected()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddBuiltInAgent(Brief);

        // Act
        var error = Record.Exception(() => builder.TayOs.AddBuiltInAgent(Brief));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
    }

    [Fact]
    public async Task ABuiltInThatReferencesAnUnregisteredToolFailsWhenTheCatalogLoads()
    {
        // Arrange
        var test = new AgentUnitHost { BuiltIns = [Brief with { Tools = [new("plugin.missing", true)] }] };

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            await using var host = test.Build();
            await using var user = await host.OpenUserAsync();
            await user.Agents.BuiltIn.LoadAsync(default);
        });

        // Assert
        Assert.Contains("plugin.missing", Assert.IsType<InvalidOperationException>(error).Message);
    }

    [Fact]
    public async Task DailyBriefingKeepsItsFingerprintWhenAllItsOptionalToolsAreMissing()
    {
        // Arrange
        var test = new AgentUnitHost { Sources = new TestSources(Guid.NewGuid()) };
        await using var host = test.Build();
        await using var user = await host.OpenUserAsync();

        // Act
        var page = await user.Agents.BuiltIn.LoadAsync(default);

        // Assert
        var card = page.Agents.Single(agent => agent.Id == DailyBriefingId);
        Assert.Equal("3228A16F08EFE3A5B90C19935D4DE42810E33A31B457751762DC8ABF94133428", card.Fingerprint);
        var start = await user.Agents.BuiltIn.StartAsync(card.Id, card.Version, new Dictionary<string, string>(), true, default);
        Assert.Equal((null, "Choose at least one source for Daily Briefing."), (start.RunId, start.Error));
    }

    [Fact]
    public async Task CardOutputIsPartOfEachVersionsSavedSnapshot()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var chat = new ScriptedChatClient("Plain result.",
            """{"type":"AdaptiveCard","version":"1.5","fallbackText":"Card.","body":[{"type":"TextBlock","text":"Card."}]}""");
        var test = new AgentUnitHost { BuiltIns = [Brief, Brief with { Version = "2", CardOutput = true }], Sources = new TestSources(owner, feed) };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var plain = await StartAsync(user, "1", feed);
        var card = await StartAsync(user, "2", feed);
        var changed = await StartAsync(user, "2", feed);
        jobs.EditInput(changed, input => input["Definition"]!["CardOutput"] = false);

        // Act
        await jobs.RunAsync(plain);
        await jobs.RunAsync(card);
        var rejected = await jobs.RunAsync(changed);

        // Assert
        Assert.Equal([false, true], chat.Runs.Select(run => run.Options!.ResponseFormat is ChatResponseFormatJson));
        Assert.Equal((WorkItemStatus.Failed, "agent_definition_changed"), (rejected.Status, rejected.Error));
        // Definitions that don't opt in keep the fingerprint queued runs were saved with.
        Assert.DoesNotContain(nameof(BuiltInAgentDefinition.CardOutput), System.Text.Json.JsonSerializer.Serialize(Brief));
    }

    [Theory]
    [InlineData("required", true)]
    [InlineData("none", false)]
    [InlineData("unlisted", false)]
    public async Task ABuiltInStartsOnlyWithItsDeclaredSourcesEvenWhenItRegistersBeforeItsTools(string selection, bool starts)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        // The host registers built-in agents before their tools.
        var test = new AgentUnitHost { BuiltIns = [Brief], Sources = new TestSources(owner, feed) };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, ownerId: owner);
        var selections = new Dictionary<string, string>();
        if (selection != "none")
        {
            selections[TestAgentTools.Feed] = TestSources.Value(feed);
        }
        if (selection == "unlisted")
        {
            selections[TestAgentTools.Named] = "a";
        }

        // Act
        var start = await user.Agents.BuiltIn.StartAsync(Brief.Id, Brief.Version, selections, true, default);

        // Assert
        Assert.Equal(starts, start.RunId is not null);
        Assert.Equal(starts, start.Error is null);
        Assert.Equal(starts ? 1 : 0, jobs.Requests.Count);
    }

    [Theory]
    [InlineData("instructions", "agent_definition_changed")]
    [InlineData("fingerprint", "agent_definition_changed")]
    [InlineData("removed", "agent_definition_unavailable")]
    public async Task AQueuedBuiltInRunNeverFallsForwardOrAcceptsASameVersionMutation(string change, string error)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var chat = new ScriptedChatClient("Unused.");
        var test = new AgentUnitHost { BuiltIns = [Brief, Brief with { Version = "2" }], Sources = new TestSources(owner, feed) };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var run = await StartAsync(user, "1", feed);
        jobs.EditInput(run, input =>
        {
            switch (change)
            {
                case "instructions":
                    input["Definition"]!["Instructions"] = "Changed.";
                    break;
                case "fingerprint":
                    // Only the fingerprint differs, as when a definition's description or tools change without a new version.
                    input["Definition"]!["BuiltInFingerprint"] = new string('B', 64);
                    break;
                default:
                    input["Definition"]!["Revision"] = "3";
                    break;
            }
        });

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, error), (outcome.Status, outcome.Error));
        Assert.Empty(chat.Runs);
    }

    [Fact]
    public async Task AQueuedBuiltInRunKeepsItsSavedVersionAfterANewerOneIsRegistered()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var chat = new ScriptedChatClient("Version one.");
        var test = new AgentUnitHost { BuiltIns = [Brief, Brief with { Version = "2", Instructions = "Write version two." }],
            Sources = new TestSources(owner, feed) };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var run = await StartAsync(user, "1", feed);

        // Act
        await jobs.RunAsync(run);

        // Assert
        Assert.Equal("1", (await user.Agents.History.ReadAsync(run, default))!.Run.Revision);
        Assert.EndsWith(Brief.Instructions, Assert.Single(chat.Runs).Options!.Instructions, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("current", AgentSubagentStatus.Current, false, null)]
    [InlineData("removed", AgentSubagentStatus.NeedsReview, true, "is no longer installed")]
    [InlineData("changed", AgentSubagentStatus.NeedsReview, true, "no longer matches its fingerprint")]
    public async Task APinnedBuiltInIsCurrentOnlyAtItsExactVersionAndFingerprint(string catalog, AgentSubagentStatus status, bool unavailable,
        string? error)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var store = new InMemoryPrivateAgentStore();
        var protection = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();
        var saving = new AgentUnitHost { BuiltIns = [Brief], Sources = new TestSources(owner, feed), PrivateAgents = store, Protection = protection };
        await using (var host = saving.Build())
        {
            await using var user = await host.OpenUserAsync(owner);
            var pinned = (await user.Agents.BuiltIn.LoadAsync(default)).Agents.Single(agent => agent.Id == Brief.Id);
            await user.Agents.PrivateAgents.SaveAsync(new PrivateAgentDraft(null, null, "Root", "Delegate.", [])
            {
                Subagents = [new AgentSubagentDraft("brief", "Summarize the selected feed.", Brief.Id, Brief.Version)
                {
                    BuiltInFingerprint = pinned.Fingerprint,
                    Sources = new Dictionary<string, string> { [TestAgentTools.Feed] = TestSources.Value(feed) }
                }]
            }, default);
        }
        BuiltInAgentDefinition[] registered = catalog switch
        {
            "current" => [Brief, Brief with { Version = "preview" }],
            "removed" => [Brief with { Version = "preview" }],
            _ => [Brief with { Description = "Changed without a new version." }]
        };
        var reading = new AgentUnitHost { BuiltIns = registered, Sources = new TestSources(owner, feed), PrivateAgents = store, Protection = protection };
        await using var readingHost = reading.Build();
        var (reader, jobs) = await reading.OpenAsync(readingHost, ownerId: owner);
        await using var _ = reader;
        // A manual start's admission compares the saved tree in the owner transaction, which PostgreSQL tests cover.
        jobs.Admit = false;

        // Act
        var card = Assert.Single((await reader.Agents.PrivateAgents.LoadAsync(default)).Agents);

        // Assert
        var pin = Assert.Single(card.Subagents);
        Assert.Equal((status, unavailable), (pin.Status, pin.Unavailable));
        var start = await Record.ExceptionAsync(() => reader.Agents.PrivateAgents.StartAsync(card.Draft.Id!.Value,
            card.Draft.Revision!.Value, true, default));
        if (error is null)
        {
            Assert.Null(start);
            Assert.Single(jobs.Requests);
            return;
        }
        Assert.Contains(error, Assert.IsType<PrivateAgentException>(start).Message, StringComparison.Ordinal);
        Assert.Empty(jobs.Requests);
    }

    private static async Task<Guid> StartAsync(TayOsTestHost.OpenedUser user, string version, AgentFeedResource feed)
    {
        var start = await user.Agents.BuiltIn.StartAsync(Brief.Id, version,
            new Dictionary<string, string> { [TestAgentTools.Feed] = TestSources.Value(feed) }, true, default);
        return start.RunId ?? throw new InvalidOperationException(start.Error);
    }
}
