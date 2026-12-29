using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Plugin;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class BuiltInAgentTests
{
    private static readonly BuiltInAgentDefinition Brief = new("plugin.brief", "1", "Brief", "Summarize selected sources.",
        "Write a briefing.", [new(TestAgentTools.Feed, true), new(TestAgentTools.Mail, false)]);
    private static readonly AgentRunToolSelection Feed = new(TestAgentTools.Feed, new AgentFeedTarget(Guid.NewGuid()));

    [Fact]
    public void DuplicateVersionsAndUnknownToolReferencesAreRejected()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddBuiltInAgent(Brief with { Tools = [new("plugin.missing", true)] });
        Assert.Throws<InvalidOperationException>(() => builder.TayOs.AddBuiltInAgent(Brief));
        using var services = builder.Services.BuildServiceProvider();
        Assert.Contains("plugin.missing", Assert.Throws<InvalidOperationException>(() => new BuiltInAgentCatalog(services)).Message);
    }

    [Fact]
    public void DailyBriefingKeepsItsFingerprintWhenAllOptionalToolsAreMissing()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddDailyBriefing();
        using var services = builder.Services.BuildServiceProvider();
        var catalog = new BuiltInAgentCatalog(services);
        var snapshot = catalog.Snapshot(DailyBriefing.Id, DailyBriefing.Version,
            [new("tayos.mail", new AgentAccountTarget("inbox"))]);

        Assert.Equal("3228A16F08EFE3A5B90C19935D4DE42810E33A31B457751762DC8ABF94133428", snapshot.BuiltInFingerprint);
        Assert.Equal("agent_definition_sources",
            Assert.Throws<JobFailedException>(() => catalog.Snapshot(DailyBriefing.Id, DailyBriefing.Version, [])).ErrorCode);
    }

    [Fact]
    public void CardOutputIsPartOfTheVersionedSnapshot()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddBuiltInAgent(Brief).AddBuiltInAgent(Brief with { Version = "2", CardOutput = true }).AddTestAgentTools();
        using var services = builder.Services.BuildServiceProvider();
        var catalog = new BuiltInAgentCatalog(services);

        Assert.False(catalog.Snapshot(Brief.Id, "1", [Feed]).CardOutput);
        var card = catalog.Snapshot(Brief.Id, "2", [Feed]);
        Assert.True(card.CardOutput);
        Assert.Equal("agent_definition_changed",
            Assert.Throws<JobFailedException>(() => catalog.Validate(card with { CardOutput = false })).ErrorCode);
        // Definitions that don't opt in keep the fingerprint queued runs were saved with.
        Assert.DoesNotContain(nameof(BuiltInAgentDefinition.CardOutput), System.Text.Json.JsonSerializer.Serialize(Brief));
    }

    [Fact]
    public void DefinitionsCanRegisterBeforeToolsAndRequireOnlyDeclaredBindings()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddBuiltInAgent(Brief).AddTestAgentTools();
        using var services = builder.Services.BuildServiceProvider();
        var catalog = new BuiltInAgentCatalog(services);
        Assert.Equal("Brief", catalog.Snapshot(Brief.Id, "1", [Feed]).BuiltInTitle);
        Assert.Equal("agent_definition_sources",
            Assert.Throws<JobFailedException>(() => catalog.Snapshot(Brief.Id, "1", [])).ErrorCode);
        Assert.Equal("agent_definition_sources",
            Assert.Throws<JobFailedException>(() => catalog.Snapshot(Brief.Id, "1", [Feed, new("other.tool", Feed.Target)])).ErrorCode);
    }

    [Fact]
    public void SavedDefinitionNeverFallsForwardOrAcceptsASameVersionMutation()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddTestAgentTools().AddBuiltInAgent(Brief).AddBuiltInAgent(Brief with { Version = "2" });
        using var services = builder.Services.BuildServiceProvider();
        var catalog = new BuiltInAgentCatalog(services);
        var snapshot = catalog.Snapshot(Brief.Id, "1", [Feed]);
        Assert.Equal("1", snapshot.Revision);
        Assert.Equal("agent_definition_changed",
            Assert.Throws<JobFailedException>(() => CatalogWith(Brief with { Description = "Changed." }, snapshot)).ErrorCode);
        Assert.Equal("agent_definition_unavailable",
            Assert.Throws<JobFailedException>(() => CatalogWith(Brief with { Version = "2" }, snapshot)).ErrorCode);

        static void CatalogWith(BuiltInAgentDefinition definition, AgentDefinitionSnapshot snapshot)
        {
            var replacement = Host.CreateApplicationBuilder();
            replacement.TayOs.AddBuiltInAgent(definition).AddTestAgentTools();
            using var provider = replacement.Services.BuildServiceProvider();
            new BuiltInAgentCatalog(provider).Validate(snapshot);
        }
    }

    [Fact]
    public void SubagentStatusOnlyUsesTheExactBuiltInVersionAndFingerprint()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddBuiltInAgent(Brief).AddBuiltInAgent(Brief with { Version = "preview" }).AddTestAgentTools();
        using var services = builder.Services.BuildServiceProvider();
        var catalog = new BuiltInAgentCatalog(services);
        var pin = new PinnedSubagent("brief", "Summarize the selected feed.", Brief.Id, Brief.Version,
            BuiltInAgentCatalog.Fingerprint(Brief), [Feed]);

        var snapshot = catalog.ResolvePin(pin);
        Assert.Equal([Feed], snapshot.Tools);
        Assert.False(catalog.DescribePin(pin).Unavailable);
        Assert.Equal(AgentSubagentStatus.Current, catalog.DescribePin(pin).Status);
        foreach (var unavailable in new[] { pin with { Revision = "removed" }, pin with { BuiltInFingerprint = new('A', 64) } })
        {
            Assert.Equal(AgentSubagentStatus.NeedsReview, catalog.DescribePin(unavailable).Status);
            Assert.True(catalog.DescribePin(unavailable).Unavailable);
            Assert.Equal("agent_subagent_unavailable",
                Assert.Throws<JobFailedException>(() => catalog.ResolvePin(unavailable)).ErrorCode);
            Assert.Equal("agent_subagent_unavailable", Assert.Throws<JobFailedException>(() => catalog.RequireAvailablePin(
                new(unavailable.FunctionName, unavailable.Description,
                    snapshot with { Revision = unavailable.Revision, BuiltInFingerprint = unavailable.BuiltInFingerprint }))).ErrorCode);
        }
    }
}
