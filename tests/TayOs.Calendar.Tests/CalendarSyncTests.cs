using System.Net;
using TayOs.Accounts;
using Microsoft.Extensions.Logging;
using TayOs.Models;
using TayOs.Services;
using Xunit;
using static TayOs.Calendar.Tests.CalendarTestHost;

namespace TayOs.Calendar.Tests;

[Trait("Category", "Unit")]
public sealed class CalendarSyncTests
{
    [Fact]
    public async Task ARefreshSavesTheAgendaBeforePublishingTheCalendarTopic()
    {
        // Arrange
        await using var test = await CreateAsync();
        var alias = test.Connect("work");
        var watch = test.User.Changes.Watch(CalendarTopics.Calendar(alias));
        var observed = new TaskCompletionSource<CalendarAccount>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var notification = watch.RegisterChangeCallback(_ =>
        {
            try
            {
                var accounts = test.Agenda.ReadAsync(default).GetAwaiter().GetResult();
                observed.SetResult(Assert.Single(accounts, account => account.Id == alias));
            }
            catch (Exception error)
            {
                observed.SetException(error);
            }
        }, null);

        // Act
        var run = await test.RunAsync(Sync(alias), alias);

        // Assert
        Assert.Equal("Synthetic calendars refreshed.", run.Outcome.Message);
        var synced = await observed.Task;
        Assert.Equal(Now, synced.SyncedAt);
        Assert.Equal("Primary", Assert.Single(synced.Included!.Calendars).Name);
        Assert.Contains(await test.User.CalendarAgentScope.ListAsync(default),
            option => option.Alias == alias && option.CalendarId == "primary");
    }

    [Theory]
    [InlineData("throttle", "calendar_throttled", typeof(TransientJobException))]
    [InlineData("offline", "calendar_unavailable", typeof(TransientJobException))]
    [InlineData("unreadable", "calendar_unreadable", typeof(JobFailedException))]
    [InlineData("continuation", "calendar_unreadable", typeof(JobFailedException))]
    public async Task AFailedReadKeepsTheCachedAgendaAndLogsOnlyApplicationDiagnostics(
        string fault, string expectedCode, Type expectedType)
    {
        // Arrange
        await using var test = await CreateAsync();
        var alias = test.Connect("work");
        await test.RunAsync(Sync(alias), alias);
        var good = Assert.Single(await test.Agenda.ReadAsync(default));
        const string continuation = "https://calendar.example.test/invalid-next-page";
        test.Provider.ReadFailure = fault switch
        {
            "throttle" => new AccountProviderException(AccountProviderFailure.Throttled),
            "offline" => new HttpRequestException("private-payload-value", null, HttpStatusCode.BadGateway),
            "unreadable" => new CalendarPayloadException("events", "$.value[*].start.dateTime"),
            _ => new CalendarPayloadException("calendars", "$.@odata.nextLink", continuation)
        };
        test.Clock.Advance(TimeSpan.FromMinutes(20));
        var log = new RecordingLogger();

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(Sync(alias), alias, log: log));

        // Assert
        var failure = Assert.IsAssignableFrom<JobFailureException>(error);
        Assert.Equal((expectedType, expectedCode), (failure.GetType(), failure.ErrorCode));
        Assert.DoesNotContain(log.Lines, line => line.Contains("private-payload-value", StringComparison.Ordinal));
        Assert.Equal(fault == "continuation", log.Lines.Contains($"Rejected continuation: {continuation}"));
        var unchanged = Assert.Single(await test.Agenda.ReadAsync(default));
        Assert.Equal(good.SyncedAt, unchanged.SyncedAt);
        Assert.Equal("Primary", Assert.Single(unchanged.Snapshot!.Calendars).Name);
    }

    [Fact]
    public async Task ARefreshWithAnUnavailableProviderAsksToReconnectAndDropsTheCachedAgenda()
    {
        // Arrange
        await using var test = await CreateAsync();
        var alias = test.Connect("work");
        await test.RunAsync(Sync(alias), alias);
        Assert.NotNull(Assert.Single(await test.Agenda.ReadAsync(default)).Snapshot);
        await test.RemoveProviderAsync(alias);

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(Sync(alias), alias));

        // Assert
        Assert.Equal("calendar_reconnect", Assert.IsType<JobReconnectException>(error).ErrorCode);
        Assert.Null(Assert.Single(await test.Agenda.ReadAsync(default)).Snapshot);
    }

    [Fact]
    public async Task ARefreshThatLostItsLeaseSavesNothingAndPublishesNothing()
    {
        // Arrange
        await using var test = await CreateAsync();
        var alias = test.Connect("work");
        var jobId = Guid.NewGuid();
        test.Store.LoseLease(jobId);

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(Sync(alias), alias, jobId));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        var account = Assert.Single(await test.Agenda.ReadAsync(default));
        Assert.Null(account.SyncedAt);
        Assert.Null(account.Snapshot);
        Assert.Empty(test.Changes.Published);
    }

    [Fact]
    public async Task ARefreshThatRacesAReconnectAsksForANewRefreshAndSavesNoAgendaForTheNewConnection()
    {
        // Arrange
        await using var test = await CreateAsync();
        var alias = test.Connect("work");
        await test.RunAsync(Sync(alias), alias);
        test.Provider.AfterRead = () => test.Reconnect(alias);

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(Sync(alias), alias));

        // Assert
        Assert.Equal("calendar_connection_changed", Assert.IsType<JobFailedException>(error).ErrorCode);
        Assert.Null(Assert.Single(await test.Agenda.ReadAsync(default)).Snapshot);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }
}
