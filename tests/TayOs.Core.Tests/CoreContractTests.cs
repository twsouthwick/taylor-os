using System.Text.Json;
using TayOs.Calendar;
using TayOs.Mail;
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
    public void WellKnownJobKindsKeepTheirNames()
    {
        Assert.Equal(
            ["AnalyzeDashboard", "SyncInbox", "EmbedMessages", "SyncCalendar", "ClassifyMessages", "BuildCleanupPreview",
                "ApplyCleanupPlan", "SummarizeMessages", "RefreshNews", "PreviewCalendarChanges", "ApplyCalendarChanges",
                "DigestMessages", "AgenticCleanupTurn", "DigestNews", "DigestInboxBriefing", "PrepareBriefingCleanup", "TriageInbox"],
            new[]
            {
                JobKind.AnalyzeDashboard, MailJobKinds.SyncInbox, MailJobKinds.EmbedMessages, CalendarJobKinds.SyncCalendar,
                MailJobKinds.ClassifyMessages, MailJobKinds.BuildCleanupPreview, MailJobKinds.ApplyCleanupPlan,
                MailJobKinds.SummarizeMessages, NewsJobKinds.RefreshNews, CalendarJobKinds.PreviewCalendarChanges,
                CalendarJobKinds.ApplyCalendarChanges, MailJobKinds.DigestMessages, MailJobKinds.AgenticCleanupTurn,
                NewsJobKinds.DigestNews, MailJobKinds.DigestInboxBriefing, MailJobKinds.PrepareBriefingCleanup, MailJobKinds.TriageInbox
            }.Select(kind => kind.Name));
        Assert.Equal(
            ["Queued=0", "Running=1", "Completed=2", "Failed=3", "Cancelled=4", "Reconnect=5"],
            Enum.GetValues<WorkItemStatus>().Select(status => $"{status}={(int)status}"));
    }

    [Fact]
    public void AJobKindIsAnOpenValueComparedAndSerializedByName()
    {
        var kind = new JobKind("Module.Refresh");

        Assert.Equal(kind, new JobKind("Module.Refresh"));
        Assert.NotEqual(kind, new JobKind("module.refresh"));
        Assert.Equal(JobKind.AnalyzeDashboard, default);
        Assert.Equal("\"Module.Refresh\"", JsonSerializer.Serialize(kind));
        Assert.Equal(kind, JsonSerializer.Deserialize<JobKind>("\"Module.Refresh\""));
        Assert.True(MailJobKinds.SyncInbox.IsAnyOf(CalendarJobKinds.SyncCalendar, new JobKind("SyncInbox")));
        Assert.Throws<ArgumentException>(() => new JobKind(new string('a', JobKind.MaxLength + 1)));
        Assert.Throws<ArgumentException>(() => new JobKind("has space"));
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

    public interface IFeatureA;
    public interface IFeatureB;
    private sealed class FeatureA : IFeatureA;
    private sealed class FeatureB : IFeatureB;
}
