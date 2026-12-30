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
        // Arrange
        var request = new TabWorkRequest("r", "module", "Job", Kind: new JobKind("Module.Job"), ConnectionAlias: alias);
        var registration = JobRegistration.For<DashboardJobPayload>(request.Kind) with { Connection = connection };

        // Act
        var thrown = Record.Exception(() => JobAdmission.RequireConnectionRules(request, alias, registration));

        // Assert
        Assert.Equal(error, thrown is null ? null : Assert.IsType<InvalidOperationException>(thrown).Message);
    }

    [Theory]
    [InlineData(null, "Select a connection before queueing this job.")]
    [InlineData("personal", null)]
    public void AnUnregisteredKindNeedsAConnection(string? alias, string? error)
    {
        // Arrange
        var request = new TabWorkRequest("r", "module", "Job", Kind: new JobKind("Module.Job"), ConnectionAlias: alias);

        // Act
        var thrown = Record.Exception(() => JobAdmission.RequireConnectionRules(request, alias));

        // Assert
        Assert.Equal(error, thrown is null ? null : Assert.IsType<InvalidOperationException>(thrown).Message);
    }

    [Fact]
    public void AnOwnerWideKindRejectsAConnectionWithItsRegisteredMessage()
    {
        // Arrange
        var request = new TabWorkRequest("r", "module", "Job", Kind: new JobKind("Module.Job"), ConnectionAlias: "personal");
        var registration = JobRegistration.For<DashboardJobPayload>(request.Kind) with
        {
            Connection = JobConnection.None, ConnectionNotUsedMessage = "This module doesn't use a connection."
        };

        // Act
        var thrown = Assert.Throws<InvalidOperationException>(() => JobAdmission.RequireConnectionRules(request, "personal", registration));

        // Assert
        Assert.Equal("This module doesn't use a connection.", thrown.Message);
    }

    [Theory]
    [InlineData("calendar", "personal", true, 7, null)]
    [InlineData("calendar", null, false, 7, null)]
    [InlineData("calendar", "work", false, 7, "Select a destination and, for import, a different source calendar.")]
    [InlineData("calendar", null, true, 7, "Select a destination and, for import, a different source calendar.")]
    [InlineData("", null, false, 7, "Select a destination and, for import, a different source calendar.")]
    [InlineData("calendar", null, false, 0, "Choose a UTC date range of 1 to 366 days.")]
    public void ACalendarChangeNeedsAValidDestinationDateRangeAndAnyRequiredSource(
        string calendarId, string? sourceConnection, bool removeMissing, int days, string? error)
    {
        // Arrange
        var destination = new CalendarSelection("work", calendarId);
        var from = new DateOnly(2026, 12, 1);
        var source = sourceConnection is null ? null : new CalendarSelection(sourceConnection, "calendar");
        var request = new CalendarChangeRequest(destination, from, from.AddDays(days), source, removeMissing);

        // Act
        var thrown = Record.Exception(request.Validate);

        // Assert
        Assert.Equal(error, thrown is null ? null : Assert.IsType<CalendarChangeRejectedException>(thrown).Message);
    }
}
