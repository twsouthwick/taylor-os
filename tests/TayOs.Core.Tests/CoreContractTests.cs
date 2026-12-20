using System.Text.Json;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class CoreBoundaryTests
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
    public void SharedContractsKeepTheirNamespaces()
    {
        Type[] models = [typeof(JobKind), typeof(WorkItemStatus), typeof(TabSummary), typeof(RecommendationItem),
            typeof(TabWorkRequest), typeof(WorkItemProgress)];

        Assert.All(models, type => Assert.Equal("TayOs.Models", type.Namespace));
        Assert.Equal("TayOs.Services", typeof(IAgentOrchestratorService).Namespace);
    }
}

[Trait("Category", "Unit")]
public sealed class PersistedContractTests
{
    // Jobs.Kind and Jobs.Status are stored by name, and both names and numbers are long-lived contracts.
    [Fact]
    public void JobEnumsKeepTheirNamesAndValues()
    {
        Assert.Equal(
            ["AnalyzeDashboard=0", "SyncInbox=1", "EmbedMessages=2", "SyncCalendar=3", "ClassifyMessages=4",
                "BuildCleanupPreview=5", "ApplyCleanupPlan=6", "SummarizeMessages=7", "RefreshNews=8",
                "PreviewCalendarChanges=9", "ApplyCalendarChanges=10", "DigestMessages=11", "AgenticCleanupTurn=12", "DigestNews=13",
                "DigestInboxBriefing=14", "PrepareBriefingCleanup=15", "TriageInbox=16"],
            Enum.GetValues<JobKind>().Select(kind => $"{kind}={(int)kind}"));
        Assert.Equal(
            ["Queued=0", "Running=1", "Completed=2", "Failed=3", "Cancelled=4", "Reconnect=5"],
            Enum.GetValues<WorkItemStatus>().Select(status => $"{status}={(int)status}"));
    }

    [Fact]
    public void TabSummaryJsonShapeIsUnchanged()
    {
        var summary = new TabSummary("s1", "Inbox", "3 read", "Synthetic", "mail");
        var json = JsonSerializer.Serialize(summary);

        Assert.Equal("""{"Id":"s1","Title":"Inbox","Value":"3 read","Description":"Synthetic","Source":"mail"}""", json);
        Assert.Equal(summary, JsonSerializer.Deserialize<TabSummary>(json));
    }

    [Fact]
    public void RecommendationItemJsonShapeIsUnchanged()
    {
        var item = new RecommendationItem("r1", "Archive", "Synthetic recommendation", 2, "mail");
        var json = JsonSerializer.Serialize(item);

        Assert.Equal("""{"Id":"r1","Title":"Archive","Description":"Synthetic recommendation","Priority":2,"Source":"mail"}""", json);
        Assert.Equal(item, JsonSerializer.Deserialize<RecommendationItem>(json));
    }

    [Fact]
    public void SavedResultsWithoutOptionalFieldsUseTheirDefaults()
    {
        var summary = JsonSerializer.Deserialize<TabSummary>("""{"Id":"s1","Title":"Inbox","Value":"3 read"}""");
        var item = JsonSerializer.Deserialize<RecommendationItem>("""{"Id":"r1","Title":"Archive","Description":"d"}""");

        Assert.Equal(new TabSummary("s1", "Inbox", "3 read"), summary);
        Assert.Equal(new RecommendationItem("r1", "Archive", "d"), item);
    }
}

[Trait("Category", "Unit")]
public sealed class WorkItemProgressTests
{
    [Theory]
    [InlineData(WorkItemStatus.Queued, false)]
    [InlineData(WorkItemStatus.Running, false)]
    [InlineData(WorkItemStatus.Completed, true)]
    [InlineData(WorkItemStatus.Failed, true)]
    [InlineData(WorkItemStatus.Cancelled, true)]
    [InlineData(WorkItemStatus.Reconnect, true)]
    public void OnlyQueuedAndRunningWorkIsActive(WorkItemStatus status, bool terminal)
    {
        var progress = Progress(status);

        Assert.Equal(terminal, progress.IsTerminal);
        Assert.Equal(!terminal, progress.CanCancel);
    }

    [Fact]
    public void ActiveWorkCanBeCancelledOnlyOnce()
    {
        Assert.False(Progress(WorkItemStatus.Running, cancelRequested: true).CanCancel);
    }

    [Theory]
    [InlineData(WorkItemStatus.Failed, true, true)]
    [InlineData(WorkItemStatus.Reconnect, true, true)]
    [InlineData(WorkItemStatus.Failed, false, false)]
    [InlineData(WorkItemStatus.Reconnect, false, false)]
    [InlineData(WorkItemStatus.Completed, true, false)]
    [InlineData(WorkItemStatus.Cancelled, true, false)]
    [InlineData(WorkItemStatus.Running, true, false)]
    [InlineData(WorkItemStatus.Queued, true, false)]
    public void OnlyFailedOrReconnectReplaySafeWorkCanBeRetried(WorkItemStatus status, bool replaySafe, bool canRetry)
    {
        Assert.Equal(canRetry, Progress(status, replaySafe: replaySafe).CanRetry);
    }

    [Theory]
    [InlineData(WorkItemStatus.Queued, "Queued")]
    [InlineData(WorkItemStatus.Running, "Running")]
    [InlineData(WorkItemStatus.Completed, "Completed")]
    [InlineData(WorkItemStatus.Failed, "Failed")]
    [InlineData(WorkItemStatus.Cancelled, "Cancelled")]
    [InlineData(WorkItemStatus.Reconnect, "Reconnect")]
    public void StatusLabelNamesTheStatus(WorkItemStatus status, string label)
    {
        Assert.Equal(label, Progress(status).StatusLabel);
    }

    private static WorkItemProgress Progress(WorkItemStatus status, bool replaySafe = false, bool cancelRequested = false) =>
        new("id", "dashboard", "Synthetic", status, 0, "", DateTimeOffset.UnixEpoch, [], [],
            CancelRequested: cancelRequested, ReplaySafe: replaySafe);
}

[Trait("Category", "Unit")]
public sealed class ConnectedAccountFeatureTests
{
    private static readonly AccountProviderKind Kind = new("synthetic", "Synthetic");

    [Fact]
    public void BoundFeaturesAreACopyThatRejectsChanges()
    {
        var source = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        source.Set<IFeatureA>(new FeatureA());
        var features = new ReadOnlyFeatureCollection(source);
        source.Set<IFeatureB>(new FeatureB());

        Assert.True(features.IsReadOnly);
        Assert.NotNull(features.Get<IFeatureA>());
        Assert.Null(features.Get<IFeatureB>());
        Assert.Throws<InvalidOperationException>(() => features.Set<IFeatureB>(new FeatureB()));
    }

    [Fact]
    public void RequireTellsAnUnsupportedFeatureFromOneTheSourceDoesntAllow()
    {
        var source = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        source.Set<IFeatureA>(new FeatureA());
        source.Set(new FeatureSupport("Synthetic", [typeof(IFeatureA), typeof(IFeatureB)]));
        IFeatureHost account = new Account(new ReadOnlyFeatureCollection(source));

        Assert.IsType<FeatureA>(account.Require<IFeatureA>());
        var notAllowed = Assert.Throws<FeatureUnavailableException>(() => account.Require<IFeatureB>());
        Assert.Equal((FeatureUnavailableReason.NotAllowed, "This Synthetic source doesn't allow IFeatureB."),
            (notAllowed.Reason, notAllowed.Message));
        var unsupported = Assert.Throws<FeatureUnavailableException>(() => account.Require<IFeatureC>());
        Assert.Equal(FeatureUnavailableReason.NotSupported, unsupported.Reason);
        Assert.Equal("Synthetic sources don't support IFeatureC.", unsupported.Message);
        Assert.Equal(("Synthetic", typeof(IFeatureC)), (unsupported.SourceKind, unsupported.Feature));
        Assert.Null(account.Get<IFeatureC>());
    }

    public interface IFeatureA;
    public interface IFeatureB;
    public interface IFeatureC;
    private sealed class FeatureA : IFeatureA;
    private sealed class FeatureB : IFeatureB;

    private sealed record Account(Microsoft.AspNetCore.Http.Features.IFeatureCollection Features) : IConnectedAccount
    {
        public string Alias => "alias";
        public AccountProviderKind Provider => Kind;
        public string DisplayName => "Synthetic";
        public Microsoft.Extensions.Primitives.IChangeToken ChangeToken => new Microsoft.Extensions.Primitives.CancellationChangeToken(CancellationToken.None);
    }
}
