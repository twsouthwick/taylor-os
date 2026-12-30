using System.Text.Json;
using TayOs.Calendar;
using TayOs.Mail;
using TayOs.Models;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class PersistedContractTests
{
    // Jobs.Kind and Jobs.Status are stored by name, and both names and numbers are long-lived contracts.
    [Fact]
    public void WellKnownJobKindsAndStatusesKeepTheirNames()
    {
        // Arrange
        JobKind[] kinds =
        [
            JobKind.AnalyzeDashboard, MailJobKinds.SyncInbox, MailJobKinds.EmbedMessages, CalendarJobKinds.SyncCalendar,
            MailJobKinds.ClassifyMessages, MailJobKinds.BuildCleanupPreview, MailJobKinds.ApplyCleanupPlan,
            MailJobKinds.SummarizeMessages, NewsJobKinds.RefreshNews, CalendarJobKinds.PreviewCalendarChanges,
            CalendarJobKinds.ApplyCalendarChanges, MailJobKinds.DigestMessages, MailJobKinds.AgenticCleanupTurn,
            NewsJobKinds.DigestNews, MailJobKinds.DigestInboxBriefing, MailJobKinds.PrepareBriefingCleanup, MailJobKinds.TriageInbox
        ];

        // Act
        var kindNames = kinds.Select(kind => kind.Name);
        var statuses = Enum.GetValues<WorkItemStatus>().Select(status => $"{status}={(int)status}");

        // Assert
        Assert.Equal(
            ["AnalyzeDashboard", "SyncInbox", "EmbedMessages", "SyncCalendar", "ClassifyMessages", "BuildCleanupPreview",
                "ApplyCleanupPlan", "SummarizeMessages", "RefreshNews", "PreviewCalendarChanges", "ApplyCalendarChanges",
                "DigestMessages", "AgenticCleanupTurn", "DigestNews", "DigestInboxBriefing", "PrepareBriefingCleanup", "TriageInbox"],
            kindNames);
        Assert.Equal(["Queued=0", "Running=1", "Completed=2", "Failed=3", "Cancelled=4", "Reconnect=5"], statuses);
    }

    [Fact]
    public void AJobKindIsAnOpenValueComparedAndSerializedByName()
    {
        // Arrange
        var kind = new JobKind("Module.Refresh");

        // Act
        var json = JsonSerializer.Serialize(kind);

        // Assert
        Assert.Equal("\"Module.Refresh\"", json);
        Assert.Equal(kind, JsonSerializer.Deserialize<JobKind>(json));
        Assert.Equal(kind, new JobKind("Module.Refresh"));
        Assert.NotEqual(kind, new JobKind("module.refresh"));
        Assert.Equal(JobKind.AnalyzeDashboard, default);
        Assert.True(MailJobKinds.SyncInbox.IsAnyOf(CalendarJobKinds.SyncCalendar, new JobKind("SyncInbox")));
    }

    public static TheoryData<string> InvalidJobKindNames => ["has space", new string('a', JobKind.MaxLength + 1)];

    [Theory]
    [MemberData(nameof(InvalidJobKindNames))]
    public void AJobKindRejectsSpacesAndOverlongNames(string name)
    {
        // Arrange
        Func<object> create = () => new JobKind(name);

        // Act & Assert
        Assert.Throws<ArgumentException>(create);
    }

    [Fact]
    public void TabSummaryJsonShapeIsUnchanged()
    {
        // Arrange
        var summary = new TabSummary("s1", "Inbox", "3 read", "Synthetic", "mail");

        // Act
        var json = JsonSerializer.Serialize(summary);

        // Assert
        Assert.Equal("""{"Id":"s1","Title":"Inbox","Value":"3 read","Description":"Synthetic","Source":"mail"}""", json);
        Assert.Equal(summary, JsonSerializer.Deserialize<TabSummary>(json));
    }

    [Fact]
    public void RecommendationItemJsonShapeIsUnchanged()
    {
        // Arrange
        var item = new RecommendationItem("r1", "Archive", "Synthetic recommendation", 2, "mail");

        // Act
        var json = JsonSerializer.Serialize(item);

        // Assert
        Assert.Equal("""{"Id":"r1","Title":"Archive","Description":"Synthetic recommendation","Priority":2,"Source":"mail"}""", json);
        Assert.Equal(item, JsonSerializer.Deserialize<RecommendationItem>(json));
    }

    [Fact]
    public void SavedResultsWithoutOptionalFieldsUseTheirDefaults()
    {
        // Arrange
        const string savedSummary = """{"Id":"s1","Title":"Inbox","Value":"3 read"}""";
        const string savedItem = """{"Id":"r1","Title":"Archive","Description":"d"}""";

        // Act
        var summary = JsonSerializer.Deserialize<TabSummary>(savedSummary);
        var item = JsonSerializer.Deserialize<RecommendationItem>(savedItem);

        // Assert
        Assert.Equal(new TabSummary("s1", "Inbox", "3 read"), summary);
        Assert.Equal(new RecommendationItem("r1", "Archive", "d"), item);
    }
}
