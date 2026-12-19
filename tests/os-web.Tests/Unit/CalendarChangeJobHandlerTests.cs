using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CalendarChangeJobHandlerTests
{
    [Fact]
    public async Task PreviewReadsOnlyAndBindsBothConnectionsAndTheUtcWindow()
    {
        var test = new Harness();

        var result = await test.Handler.RunAsync(new("Calendar", "Preview", null) { CalendarChange = test.Request },
            new(test.Preview, test.Queue), default);

        var plan = Assert.IsType<CalendarChangePlan>(result.Result.CalendarPlan);
        Assert.Equal(test.Preview.OwnerId, plan.Owner);
        Assert.Equal(test.Preview.Id, plan.PreviewId);
        Assert.Equal(test.Source, plan.Source);
        Assert.Equal(test.Destination, plan.Destination);
        Assert.Equal(test.Request, plan.Request);
        Assert.Equal(test.Clock.GetUtcNow().AddMinutes(15), plan.Expires);
        Assert.Contains(result.Result.Summaries, row => row.Description?.Contains("2027-12-19 UTC (end excluded)") == true);
        Assert.Equal(1, test.Outlook.Reads);
        Assert.Equal(0, test.Outlook.Writes);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("expires")]
    [InlineData("source generation")]
    [InlineData("destination revision")]
    [InlineData("provider data")]
    public async Task ApplyCannotWriteAStaleOrMismatchedReview(string stale)
    {
        var test = new Harness();
        switch (stale)
        {
            case "owner":
                test.Queue.ReadResult(test.Preview).Returns(new JobResult([], [], 0, 0)
                    { CalendarPlan = test.Plan with { Owner = Guid.NewGuid() } });
                break;
            case "expires":
                test.Clock.Advance(TimeSpan.FromMinutes(15));
                break;
            case "source generation":
                test.Safety.ReadAsync(test.Preview.OwnerId, test.Source.Alias, default)
                    .Returns(test.Source with { Generation = test.Source.Generation + 1 });
                break;
            case "destination revision":
                test.Safety.ReadAsync(test.Preview.OwnerId, test.Destination.Alias, default)
                    .Returns(test.Destination with { Revision = Guid.NewGuid() });
                break;
            case "provider data":
                test.Outlook.Changes = test.Plan.Changes with { Actions = [test.Plan.Changes.Actions[1]] };
                break;
        }

        var error = await Assert.ThrowsAsync<JobFailedException>(() => test.ApplyAsync());

        Assert.Equal("calendar_preview_stale", error.ErrorCode);
        Assert.Equal(0, test.Outlook.Writes);
    }

    [Fact]
    public async Task CancellationDuringARequestKeepsItsReceiptAndStopsBeforeTheNextWrite()
    {
        var test = new Harness();
        using var cancel = new CancellationTokenSource();
        test.Safety.GuardWriteAsync(Arg.Any<JobLease>(), test.Plan, cancel.Token).Returns(test.Outlook.Guard);
        test.Outlook.AfterWrite = () => { cancel.Cancel(); return null; };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => test.ApplyAsync(cancel.Token));

        Assert.Equal(1, test.Outlook.Writes);
        Assert.Equal(["Applied", "Untouched", "Untouched"], test.LastReceipt);
    }

    [Theory]
    [InlineData(true, "Outcome unconfirmed")]
    [InlineData(false, "Failed")]
    public async Task AnUnconfirmedOrFailedRequestPreservesAppliedAndUntouchedRows(bool ambiguous, string state)
    {
        var test = new Harness();
        test.Outlook.AfterWrite = () => test.Outlook.Writes == 2
            ? ambiguous ? new HttpRequestException() : new JobFailedException("calendar_stale_event", "An event changed.") : null;

        var result = await test.ApplyAsync();

        Assert.Equal(2, test.Outlook.Writes);
        Assert.Equal(1, result.Result.SuccessfulSteps);
        Assert.Equal(1, result.Result.FailedSteps);
        Assert.Equal(["Applied", state, "Untouched"], test.LastReceipt);
    }

    [Fact]
    public void WindowIsUtcAndNeverExceeds366Days()
    {
        var request = new CalendarChangeRequest(new("outlook", "calendar"), new(2026, 3, 8), null);
        var (start, end) = request.GetWindow();
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 0, 0, 0, TimeSpan.Zero), start);
        Assert.Equal(TimeSpan.FromDays(366), end - start);
        Assert.Throws<CalendarChangeRejectedException>(() => (request with { Until = request.From }).GetWindow());
        Assert.Throws<CalendarChangeRejectedException>(() => (request with { Until = request.From.AddDays(367) }).GetWindow());
    }

    private sealed class Harness
    {
        public FakeTimeProvider Clock { get; } = new(new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        public CalendarSelection DestinationSelection { get; } = new("destination", "dest-calendar");
        public CalendarSelection SourceSelection { get; } = new("source", "source-calendar");
        public CalendarConnection Destination { get; } = new("destination", Guid.NewGuid(), 2);
        public CalendarConnection Source { get; } = new("source", Guid.NewGuid(), 5);
        public CalendarChangeRequest Request => new(DestinationSelection, new(2026, 12, 18), null, SourceSelection);
        public JobSnapshot Preview { get; } = new() { OwnerId = Guid.NewGuid(), Id = Guid.NewGuid(), ConnectionAlias = "destination",
            Kind = JobKind.PreviewCalendarChanges, Status = WorkItemStatus.Completed };
        public CalendarChangePlan Plan { get; }
        public IJobQueue Queue { get; } = Substitute.For<IJobQueue>();
        public ICalendarChangeSafety Safety { get; } = Substitute.For<ICalendarChangeSafety>();
        public SyntheticOutlook Outlook { get; } = new();
        public CalendarChangeJobHandler Handler { get; }
        public string[] LastReceipt { get; private set; } = [];

        public Harness()
        {
            var settings = new ConnectedAccountSettings(key => key switch
            {
                "GRAPH_CLIENT_ID" => "11223344-5566-4788-9000-112233445566",
                "GRAPH_CLIENT_SECRET" => "synthetic-secret",
                "GRAPH_TENANT_ID" => "consumers",
                "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://example.test",
                _ => null
            });
            var accounts = Substitute.For<IConnectedAccountStore>();
            var registration = settings.Find(ConnectedAccountSettings.Graph)!;
            foreach (var connection in new[] { Source, Destination })
            {
                accounts.GetGrantAsync(Preview.OwnerId, connection.Alias, Arg.Any<CancellationToken>()).Returns(
                    new MailboxGrant(connection.Alias, "graph", $"test-{connection.Alias}", connection.Revision,
                        new("test-access", "test-refresh", Clock.GetUtcNow().AddHours(1), registration.ClientId), [],
                        Capabilities: ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar));
                Safety.ReadAsync(Preview.OwnerId, connection.Alias, Arg.Any<CancellationToken>()).Returns(connection);
            }
            accounts.ListAsync(Preview.OwnerId, Arg.Any<CancellationToken>()).Returns(
                [new("source", "graph", "Source account"), new("destination", "graph", "Destination account")]);
            Plan = new(Preview.OwnerId, Preview.Id, Clock.GetUtcNow().AddMinutes(15), Request, Destination, Source, Outlook.Changes);
            Queue.GetAsync(Preview.OwnerId, Preview.Id, Arg.Any<CancellationToken>()).Returns(Preview);
            Queue.ReadResult(Preview).Returns(new JobResult([], [], 0, 0) { CalendarPlan = Plan });
            Queue.CheckpointAsync(Arg.Any<JobSnapshot>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(),
                Arg.Any<JobResult>(), Arg.Any<CancellationToken>()).Returns(true);
            Queue.CheckpointProviderReceiptAsync(Arg.Any<JobSnapshot>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(),
                Arg.Any<JobResult>(), Arg.Any<CancellationToken>()).Returns(call =>
                {
                    LastReceipt = call.Arg<JobResult>().Summaries.Select(summary => summary.Value).ToArray();
                    return true;
                });
            Safety.GuardWriteAsync(Arg.Any<JobLease>(), Plan, Arg.Any<CancellationToken>()).Returns(Outlook.Guard);
            Handler = new(Queue, Safety, accounts, Substitute.For<IOutlookCalendarProvider>(), Outlook, settings,
                Clock, NullLogger<CalendarChangeJobHandler>.Instance);
        }

        public Task<JobOutcome> ApplyAsync(CancellationToken ct = default) => Handler.RunAsync(
            new("Calendar", "Apply", null) { CalendarPreviewId = Preview.Id },
            new(Preview with { Kind = JobKind.ApplyCalendarChanges, Id = Guid.NewGuid(), Status = WorkItemStatus.Running }, Queue), ct);
    }

    private sealed class SyntheticOutlook : IOutlookCalendarChanges
    {
        public CalendarChangeSet Changes { get; set; } = new("Destination", "Source",
            [new("1", "Add", "First", "date"), new("2", "Add", "Second", "date"), new("3", "Add", "Third", "date")], []);
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public IAsyncDisposable Guard { get; } = Substitute.For<IAsyncDisposable>();
        public Func<Exception?>? AfterWrite { get; set; }

        public Task<CalendarChangeSet> PreviewAsync(CalendarChangeRequest request, MailboxGrant destination,
            MailboxGrant? source, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Changes);
        }

        public async Task<string?> ApplyAsync(CalendarSelection destination, MailboxGrant grant, CalendarChange change,
            IReadOnlyDictionary<string, string> created, Func<CancellationToken, Task<IAsyncDisposable>> beforeWrite, CancellationToken ct)
        {
            await using var guard = await beforeWrite(ct);
            Writes++;
            if (AfterWrite?.Invoke() is { } error)
            {
                throw error;
            }
            return "synthetic-" + change.Key;
        }
    }
}
