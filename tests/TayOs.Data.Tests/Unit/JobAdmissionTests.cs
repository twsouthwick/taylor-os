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
    [InlineData(JobKind.DigestMessages, nameof(JobCoalescing.SameKind))]
    [InlineData(JobKind.DigestNews, nameof(JobCoalescing.SameKind))]
    [InlineData(JobKind.SyncCalendar, nameof(JobCoalescing.SameKindAndConnection))]
    [InlineData(JobKind.SyncInbox, nameof(JobCoalescing.SameKindAndConnection))]
    [InlineData(JobKind.TriageInbox, nameof(JobCoalescing.SameKindAndConnection))]
    [InlineData(JobKind.RefreshNews, nameof(JobCoalescing.NewsRefresh))]
    [InlineData(JobKind.ApplyCleanupPlan, nameof(JobCoalescing.None))]
    [InlineData(JobKind.ApplyCalendarChanges, nameof(JobCoalescing.None))]
    [InlineData(JobKind.SummarizeMessages, nameof(JobCoalescing.None))]
    [InlineData(JobKind.AgenticCleanupTurn, nameof(JobCoalescing.None))]
    public void OnlyRepeatableRefreshesCoalesceWithActiveWork(JobKind kind, string expected) =>
        Assert.Equal(Enum.Parse<JobCoalescing>(expected), JobAdmission.Coalescing(kind));

    [Theory]
    [InlineData(JobKind.RefreshNews, null, ":news")]
    [InlineData(JobKind.DigestNews, null, ":news")]
    [InlineData(JobKind.DigestMessages, null, ":messages")]
    [InlineData(JobKind.AnalyzeDashboard, null, "")]
    [InlineData(JobKind.SyncInbox, "personal", "personal")]
    [InlineData(JobKind.ApplyCleanupPlan, "personal", "personal")]
    public void OwnerWideWorkHasItsOwnLaneAndConnectionWorkSharesTheConnectionsLane(JobKind kind, string? alias, string lane) =>
        Assert.Equal(lane, JobAdmission.Lane(kind, alias));

    public static TheoryData<JobKind, string?, string?> ConnectionRules => new()
    {
        { JobKind.RefreshNews, "personal", "News refresh does not use a mailbox connection." },
        { JobKind.DigestMessages, "personal", "The Messages digest covers every connection; don't select one." },
        { JobKind.DigestNews, "personal", "The News digest does not use a mailbox connection." },
        { JobKind.SyncInbox, null, "Select a connection before queueing this job." },
        { JobKind.AgenticCleanupTurn, "personal", "Ask for cleanup in at most 1000 characters, with at most 5 earlier requests." },
        { JobKind.RefreshNews, null, null },
        { JobKind.DigestMessages, null, null },
        { JobKind.AnalyzeDashboard, null, null },
        { JobKind.SyncInbox, "personal", null },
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
        var request = new TabWorkRequest("r", "mail", "Cleanup", Kind: JobKind.AgenticCleanupTurn, ConnectionAlias: "personal")
        {
            CleanupChat = valid
        };

        JobAdmission.RequireConnectionRules(request, "personal");
        Assert.Throws<InvalidOperationException>(() => JobAdmission.RequireConnectionRules(
            request with { CleanupChat = new CleanupChatTurn(new string('a', CleanupChatTurn.MaxMessageLength + 1)) }, "personal"));
        Assert.Throws<InvalidOperationException>(() => JobAdmission.RequireConnectionRules(
            request with { Kind = JobKind.SyncInbox }, "personal"));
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
