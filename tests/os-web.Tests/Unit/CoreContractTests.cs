using System.Text.Json;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CoreContractTests
{
    private static readonly string[] ForbiddenReferencePrefixes =
    [
        "Microsoft.EntityFrameworkCore",
        "Microsoft.AspNetCore",
        "Npgsql",
        "Pgvector",
        "Microsoft.Graph",
        "Microsoft.Identity",
        "Google.",
        "GitHub.Copilot",
        "Microsoft.Agents",
        "Aspire",
        "StackExchange.Redis",
        "TayOs,",
    ];

    [Fact]
    public void CoreReferencesNoPersistenceWebProviderOrHostAssemblies()
    {
        var core = typeof(IAgentOrchestratorService).Assembly;
        Assert.Equal("TayOs.Core", core.GetName().Name);

        var forbidden = core.GetReferencedAssemblies()
            .Select(reference => reference.FullName)
            .Where(name => ForbiddenReferencePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            .ToList();
        Assert.Empty(forbidden);
    }

    [Fact]
    public void SharedContractsLiveInCoreWithUnchangedNamespaces()
    {
        Type[] contracts = [typeof(JobKind), typeof(WorkItemStatus), typeof(TabSummary), typeof(RecommendationItem),
            typeof(TabWorkRequest), typeof(WorkItemProgress), typeof(IAgentOrchestratorService)];

        Assert.All(contracts, type => Assert.Equal("TayOs.Core", type.Assembly.GetName().Name));
        Assert.Equal("TayOs.Services", typeof(IAgentOrchestratorService).Namespace);
        Assert.All(contracts.Where(type => type != typeof(IAgentOrchestratorService)),
            type => Assert.Equal("TayOs.Models", type.Namespace));
    }

    // Jobs.Kind and Jobs.Status are stored by name, and both names and numbers are long-lived contracts.
    [Fact]
    public void PersistedJobEnumsKeepTheirNamesAndValues()
    {
        Assert.Equal(
            ["AnalyzeDashboard=0", "SyncInbox=1", "EmbedMessages=2", "SyncCalendar=3", "ClassifyMessages=4",
                "BuildCleanupPreview=5", "ApplyCleanupPlan=6", "SummarizeMessages=7", "RefreshNews=8"],
            Enum.GetValues<JobKind>().Select(kind => $"{kind}={(int)kind}"));
        Assert.Equal(
            ["Queued=0", "Running=1", "Completed=2", "Failed=3", "Cancelled=4", "Reconnect=5"],
            Enum.GetValues<WorkItemStatus>().Select(status => $"{status}={(int)status}"));
    }

    [Fact]
    public void PersistedJobResultJsonShapeIsUnchanged()
    {
        var result = new JobResult(
            [new TabSummary("s1", "Inbox", "3 read", "Synthetic", "mail")],
            [new RecommendationItem("r1", "Archive", "Synthetic recommendation", 2, "mail")],
            1, 0);

        const string expected =
            """
            {"Summaries":[{"Id":"s1","Title":"Inbox","Value":"3 read","Description":"Synthetic","Source":"mail"}],"Recommendations":[{"Id":"r1","Title":"Archive","Description":"Synthetic recommendation","Priority":2,"Source":"mail"}],"SuccessfulSteps":1,"FailedSteps":0}
            """;
        var json = JsonSerializer.Serialize(result);

        Assert.Equal(expected, json);
        Assert.Equal(result.Summaries, JsonSerializer.Deserialize<JobResult>(json)!.Summaries);
    }
}
