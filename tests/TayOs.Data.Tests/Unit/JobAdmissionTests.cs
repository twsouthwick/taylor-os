using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// Database-free queue admission rules. Owner-lock serialization, idempotency, coalescing against saved jobs and lease
/// fencing are covered against PostgreSQL in <c>PostgresJobQueueTests</c>, and each kind's registered lane and coalescing in
/// os-web's <c>JobRegistrationTests</c>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class JobAdmissionTests
{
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

    [Theory]
    [InlineData(JobConnection.None, null, null)]
    [InlineData(JobConnection.None, "personal", "This job covers every connection; don't select one.")]
    [InlineData(JobConnection.Required, null, "Select a connection before queueing this job.")]
    [InlineData(JobConnection.Required, "personal", null)]
    public void AModuleKindNamesAConnectionAsItsRegistrationSays(JobConnection connection, string? alias, string? error)
    {
        var request = new TabWorkRequest("r", "module", "Job", Kind: new JobKind("Module.Job"), ConnectionAlias: alias);

        var thrown = Record.Exception(() => JobAdmission.RequireConnectionRules(request, alias, connection));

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
