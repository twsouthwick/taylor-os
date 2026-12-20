using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// Database-free queue admission rules. Owner-lock serialization, idempotency, coalescing against saved jobs and lease
/// fencing are covered against PostgreSQL in <c>PostgresJobQueueTests</c>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class JobAdmissionTests
{
    [Theory]
    [InlineData(MailJobKinds.DigestMessages, nameof(JobCoalescing.SameKind))]
    [InlineData(NewsJobKinds.DigestNews, nameof(JobCoalescing.SameKind))]
    [InlineData(CalendarJobKinds.SyncCalendar, nameof(JobCoalescing.SameKindAndConnection))]
    [InlineData(MailJobKinds.SyncInbox, nameof(JobCoalescing.SameKindAndConnection))]
    [InlineData(MailJobKinds.TriageInbox, nameof(JobCoalescing.SameKindAndConnection))]
    [InlineData(NewsJobKinds.RefreshNews, nameof(JobCoalescing.NewsRefresh))]
    [InlineData(MailJobKinds.ApplyCleanupPlan, nameof(JobCoalescing.None))]
    [InlineData(CalendarJobKinds.ApplyCalendarChanges, nameof(JobCoalescing.None))]
    [InlineData(MailJobKinds.SummarizeMessages, nameof(JobCoalescing.None))]
    [InlineData(MailJobKinds.AgenticCleanupTurn, nameof(JobCoalescing.None))]
    public void OnlyRepeatableRefreshesCoalesceWithActiveWork(JobKind kind, string expected) =>
        Assert.Equal(Enum.Parse<JobCoalescing>(expected), JobAdmission.Coalescing(kind));

    [Theory]
    [InlineData(NewsJobKinds.RefreshNews, null, ":news")]
    [InlineData(NewsJobKinds.DigestNews, null, ":news")]
    [InlineData(MailJobKinds.DigestMessages, null, ":messages")]
    [InlineData(JobKind.AnalyzeDashboard, null, "")]
    [InlineData(MailJobKinds.SyncInbox, "personal", "personal")]
    [InlineData(MailJobKinds.ApplyCleanupPlan, "personal", "personal")]
    public void OwnerWideWorkHasItsOwnLaneAndConnectionWorkSharesTheConnectionsLane(JobKind kind, string? alias, string lane) =>
        Assert.Equal(lane, JobAdmission.Lane(kind, alias));

    public static TheoryData<JobKind, string?, string?> ConnectionRules => new()
    {
        { NewsJobKinds.RefreshNews, "personal", "News refresh does not use a mailbox connection." },
        { MailJobKinds.DigestMessages, "personal", "The Messages digest covers every connection; don't select one." },
        { NewsJobKinds.DigestNews, "personal", "The News digest does not use a mailbox connection." },
        { MailJobKinds.SyncInbox, null, "Select a connection before queueing this job." },
        { MailJobKinds.AgenticCleanupTurn, "personal", "Ask for cleanup in at most 1000 characters, with at most 5 earlier requests." },
        { NewsJobKinds.RefreshNews, null, null },
        { MailJobKinds.DigestMessages, null, null },
        { JobKind.AnalyzeDashboard, null, null },
        { MailJobKinds.SyncInbox, "personal", null },
    };

    [Theory]
    [MemberData(nameof(ConnectionRules))]
    public void ARequestNamesAConnectionExactlyWhenItsKindUsesOne(JobKind kind, string? alias, string? error)
    {
        var request = new TabWorkRequest("r", "mail", "Job", Kind: kind, ConnectionAlias: alias);

        var thrown = Record.Exception(() => JobAdmission.RequireConnectionRules(request, alias));

        Assert.Equal(error, thrown is null ? null : Assert.IsType<InvalidOperationException>(thrown).Message);
    }

    [Fact]
    public void ACleanupChatIsOnlyForAgenticCleanupAndWithinItsLimits()
    {
        var valid = new CleanupChatTurn("Archive old receipts");
        var request = new TabWorkRequest("r", "mail", "Cleanup", Kind: MailJobKinds.AgenticCleanupTurn, ConnectionAlias: "personal")
        {
            CleanupChat = valid
        };

        JobAdmission.RequireConnectionRules(request, "personal");
        Assert.Throws<InvalidOperationException>(() => JobAdmission.RequireConnectionRules(
            request with { CleanupChat = new CleanupChatTurn(new string('a', CleanupChatTurn.MaxMessageLength + 1)) }, "personal"));
        Assert.Throws<InvalidOperationException>(() => JobAdmission.RequireConnectionRules(
            request with { Kind = MailJobKinds.SyncInbox }, "personal"));
    }

    [Fact]
    public void ACalendarChangeNeedsADestinationAndADifferentSourceToImport()
    {
        var destination = new CalendarSelection("work", "calendar");
        var from = new DateOnly(2026, 12, 1);

        JobAdmission.ValidateCalendarChange(new(destination, from, from.AddDays(7), new("personal", "calendar"), RemoveMissing: true));
        JobAdmission.ValidateCalendarChange(new(destination, from, from.AddDays(7)));
        Assert.Throws<CalendarChangeRejectedException>(() => JobAdmission.ValidateCalendarChange(new(destination, from, from.AddDays(7), destination)));
        Assert.Throws<CalendarChangeRejectedException>(() => JobAdmission.ValidateCalendarChange(new(destination, from, from.AddDays(7), RemoveMissing: true)));
        Assert.Throws<CalendarChangeRejectedException>(() => JobAdmission.ValidateCalendarChange(new(new("work", ""), from, from.AddDays(7))));
        Assert.Throws<CalendarChangeRejectedException>(() => JobAdmission.ValidateCalendarChange(new(destination, from, from)));
    }
}
