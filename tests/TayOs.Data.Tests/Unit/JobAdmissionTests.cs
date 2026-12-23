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
    [Theory]
    [InlineData(JobConnection.None, null, null)]
    [InlineData(JobConnection.None, "personal", "This job covers every connection; don't select one.")]
    [InlineData(JobConnection.Required, null, "Select a connection before queueing this job.")]
    [InlineData(JobConnection.Required, "personal", null)]
    [InlineData(JobConnection.Optional, null, null)]
    [InlineData(JobConnection.Optional, "personal", null)]
    public void AKindNamesAConnectionAsItsRegistrationSays(JobConnection connection, string? alias, string? error)
    {
        var request = new TabWorkRequest("r", "module", "Job", Kind: new JobKind("Module.Job"), ConnectionAlias: alias);
        var registration = JobRegistration.For<DashboardJobPayload>(request.Kind) with { Connection = connection };

        var thrown = Record.Exception(() => JobAdmission.RequireConnectionRules(request, alias, registration));

        Assert.Equal(error, thrown is null ? null : Assert.IsType<InvalidOperationException>(thrown).Message);
    }

    [Theory]
    [InlineData(null, "Select a connection before queueing this job.")]
    [InlineData("personal", null)]
    public void AnUnregisteredKindNeedsAConnection(string? alias, string? error)
    {
        var request = new TabWorkRequest("r", "module", "Job", Kind: new JobKind("Module.Job"), ConnectionAlias: alias);

        var thrown = Record.Exception(() => JobAdmission.RequireConnectionRules(request, alias));

        Assert.Equal(error, thrown is null ? null : Assert.IsType<InvalidOperationException>(thrown).Message);
    }

    [Fact]
    public void AnOwnerWideKindRejectsAConnectionWithItsRegisteredMessage()
    {
        var request = new TabWorkRequest("r", "module", "Job", Kind: new JobKind("Module.Job"), ConnectionAlias: "personal");
        var registration = JobRegistration.For<DashboardJobPayload>(request.Kind) with
        {
            Connection = JobConnection.None, ConnectionNotUsedMessage = "This module doesn't use a connection."
        };

        var thrown = Assert.Throws<InvalidOperationException>(() => JobAdmission.RequireConnectionRules(request, "personal", registration));

        Assert.Equal("This module doesn't use a connection.", thrown.Message);
    }

    [Fact]
    public void ACalendarChangeNeedsADestinationAndADifferentSourceToImport()
    {
        var destination = new CalendarSelection("work", "calendar");
        var from = new DateOnly(2026, 12, 1);

        new CalendarChangeRequest(destination, from, from.AddDays(7), new("personal", "calendar"), RemoveMissing: true).Validate();
        new CalendarChangeRequest(destination, from, from.AddDays(7)).Validate();
        Assert.Throws<CalendarChangeRejectedException>(() => new CalendarChangeRequest(destination, from, from.AddDays(7), destination).Validate());
        Assert.Throws<CalendarChangeRejectedException>(() => new CalendarChangeRequest(destination, from, from.AddDays(7), RemoveMissing: true).Validate());
        Assert.Throws<CalendarChangeRejectedException>(() => new CalendarChangeRequest(new("work", ""), from, from.AddDays(7)).Validate());
        Assert.Throws<CalendarChangeRejectedException>(() => new CalendarChangeRequest(destination, from, from).Validate());
    }
}
