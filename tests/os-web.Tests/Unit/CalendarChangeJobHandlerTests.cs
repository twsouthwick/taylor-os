using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CalendarChangeJobHandlerTests
{
    private const ConnectedAccountCapabilities MailAndCalendar = ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar;

    [Fact]
    public async Task PreviewReadsOnlyAndBindsBothConnectionsAndTheUtcWindow()
    {
        var test = new Harness();

        var result = await test.Handler.RunAsync(new("Calendar", "Preview", null) { CalendarChange = test.Request },
            new WorkerJobExecution(test.Preview, test.Leases), default);

        var plan = Assert.IsType<CalendarChangePlan>(result.Result.CalendarPlan);
        Assert.Equal(test.Preview.OwnerId, plan.Owner);
        Assert.Equal(test.Preview.Id, plan.PreviewId);
        Assert.Equal(test.Source, plan.Source);
        Assert.Equal(test.Destination, plan.Destination);
        Assert.Equal(test.Request, plan.Request);
        Assert.Equal(test.Clock.GetUtcNow().AddMinutes(15), plan.Expires);
        Assert.Contains(result.Result.Summaries, row => row.Description?.Contains("2027-12-19 UTC (end excluded)") == true);
        Assert.Equal(1, test.Outlook.Reads);
        Assert.Same(test.SourceCalendar, test.Outlook.LastSource);
        Assert.Equal(0, test.Outlook.Writes);
    }

    [Theory]
    [InlineData(CalendarChangeFailureKind.Permanent, typeof(JobFailedException))]
    [InlineData(CalendarChangeFailureKind.ReconnectRequired, typeof(JobReconnectException))]
    public async Task AProviderPreviewFailureKeepsItsKindCodeAndMessage(CalendarChangeFailureKind kind, Type jobFailureType)
    {
        var test = new Harness();
        var calendar = Substitute.For<ICalendarWriteFeature>();
        var failure = new CalendarChangeFailureException("calendar_read_only", "The destination Outlook calendar is not writable.", kind);
        calendar.PreviewAsync(test.Request, test.SourceCalendar, default)
            .Returns(Task.FromException<CalendarChangeSet>(failure));
        test.Bind(test.Destination, TestAccountProviders.GraphKind, calendar);

        var error = await Assert.ThrowsAnyAsync<JobFailureException>(() => test.Handler.RunAsync(
            new("Calendar", "Preview", null) { CalendarChange = test.Request }, new WorkerJobExecution(test.Preview, test.Leases), default));

        Assert.Equal((jobFailureType, failure.ErrorCode, failure.Message), (error.GetType(), error.ErrorCode, error.UserMessage));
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
                    .WithCalendarPlan(test.Plan with { Owner = Guid.NewGuid() }));
                break;
            case "expires":
                test.Clock.Advance(TimeSpan.FromMinutes(15));
                break;
            case "source generation":
                test.Safety.ReadAsync(test.Source.Alias, default)
                    .Returns(test.Source with { Generation = test.Source.Generation + 1 });
                break;
            case "destination revision":
                test.Safety.ReadAsync(test.Destination.Alias, default)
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
    [InlineData("transport", "Outcome unconfirmed")]
    [InlineData("provider unconfirmed", "Outcome unconfirmed")]
    [InlineData("provider rejected", "Failed")]
    public async Task AnUnconfirmedOrFailedRequestPreservesAppliedAndUntouchedRows(string failure, string state)
    {
        var test = new Harness();
        test.Outlook.AfterWrite = () => test.Outlook.Writes != 2 ? null : failure switch
        {
            "transport" => new HttpRequestException(),
            "provider unconfirmed" => new CalendarChangeFailureException("calendar_write_unconfirmed", "The write was not confirmed.",
                CalendarChangeFailureKind.OutcomeUnconfirmed),
            _ => new CalendarChangeFailureException("calendar_stale_event", "An event changed.")
        };

        var result = await test.ApplyAsync();

        Assert.Equal(2, test.Outlook.Writes);
        Assert.Equal(1, result.Result.SuccessfulSteps);
        Assert.Equal(1, result.Result.FailedSteps);
        Assert.Equal(["Applied", state, "Untouched"], test.LastReceipt);
        if (failure == "provider rejected") Assert.Equal("An event changed.", result.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADestinationWithoutCalendarWritesIsNeverReadOrWritten(bool providerSupportsWrites)
    {
        var test = new Harness();
        // An Outlook grant without calendar access needs a reconnect; Google accounts can't be changed at all.
        test.Bind(test.Destination, TestAccountProviders.Settings().Kind(providerSupportsWrites ? ConnectedAccountProviders.Graph : ConnectedAccountProviders.Google)!,
            feature: null, providerSupportsWrites ? ConnectedAccountCapabilities.Mail : MailAndCalendar);

        var error = await Assert.ThrowsAnyAsync<JobFailureException>(() => test.Handler.RunAsync(
            new("Calendar", "Preview", null) { CalendarChange = test.Request }, new WorkerJobExecution(test.Preview, test.Leases), default));

        if (providerSupportsWrites)
        {
            Assert.Equal("calendar_reconnect", Assert.IsType<JobReconnectException>(error).ErrorCode);
        }
        else
        {
            Assert.Equal("calendar_changes_not_supported", Assert.IsType<JobFailedException>(error).ErrorCode);
            Assert.Equal("Google calendars can't be changed here. No calendar changes were made.", error.UserMessage);
        }
        Assert.Equal(0, test.Outlook.Reads);
        Assert.Equal(0, test.Outlook.Writes);
    }

    [Fact]
    public async Task ADestinationWhosePolicyDeniesWritesReportsItIsNotAllowed()
    {
        var test = new Harness();
        test.Bind(test.Destination, TestAccountProviders.GraphKind, feature: null, denied: true);

        var error = await Assert.ThrowsAsync<JobFailedException>(() => test.Handler.RunAsync(
            new("Calendar", "Preview", null) { CalendarChange = test.Request }, new WorkerJobExecution(test.Preview, test.Leases), default));

        Assert.Equal(("calendar_changes_not_allowed", "Calendar changes aren't allowed for this account. No calendar changes were made."),
            (error.ErrorCode, error.UserMessage));
        Assert.Equal(0, test.Outlook.Reads);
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
            Kind = CalendarJobKinds.PreviewCalendarChanges, Status = WorkItemStatus.Completed };
        public CalendarChangePlan Plan { get; }
        public IJobLeaseStore Leases { get; } = Substitute.For<IJobLeaseStore>();
        public IJobQueue Queue { get; } = Substitute.For<IJobQueue>();
        public ICalendarChangeSafety Safety { get; } = Substitute.For<ICalendarChangeSafety>();
        public SyntheticOutlook Outlook { get; } = new();
        public ICalendarWriteFeature SourceCalendar { get; } = Substitute.For<ICalendarWriteFeature>();
        public IConnectedAccountBinder Binder { get; } = Substitute.For<IConnectedAccountBinder>();
        private readonly Dictionary<string, AccountGrant> _grants = [];
        private readonly IConnectedAccountStore _accounts;
        public CalendarChangeJobHandler Handler { get; }
        public string[] LastReceipt { get; private set; } = [];

        public Harness()
        {
            var accounts = Substitute.For<IConnectedAccountStore>();
            _accounts = accounts;
            foreach (var connection in new[] { Source, Destination })
            {
                Safety.ReadAsync(connection.Alias, Arg.Any<CancellationToken>()).Returns(connection);
            }
            Binder.BindAsync(default!, default).ReturnsForAnyArgs((IConnectedAccount?)null);
            Bind(Destination, TestAccountProviders.GraphKind, Outlook);
            Bind(Source, TestAccountProviders.GraphKind, SourceCalendar);
            accounts.ListAsync(Arg.Any<CancellationToken>()).Returns(
                [new("source", "graph", "Source account"), new("destination", "graph", "Destination account")]);
            Plan = new(Preview.OwnerId, Preview.Id, Clock.GetUtcNow().AddMinutes(15), Request, Destination, Source, Outlook.Changes);
            Queue.GetAsync(Preview.Id, Arg.Any<CancellationToken>()).Returns(Preview);
            Queue.ReadResult(Preview).Returns(new JobResult([], [], 0, 0).WithCalendarPlan(Plan));
            Leases.CheckpointAsync(Arg.Any<JobSnapshot>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(),
                Arg.Any<JobResult>(), Arg.Any<CancellationToken>()).Returns(true);
            Leases.CheckpointCalendarReceiptAsync(Arg.Any<JobSnapshot>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(),
                Arg.Any<JobResult>(), Arg.Any<CancellationToken>()).Returns(call =>
                {
                    LastReceipt = call.Arg<JobResult>().Summaries.Select(summary => summary.Value).ToArray();
                    return true;
                });
            Safety.GuardWriteAsync(Arg.Any<JobLease>(), Plan, Arg.Any<CancellationToken>()).Returns(Outlook.Guard);
            var services = new ServiceCollection().AddOptions().AddSingleton<ConnectedAccountScopes>();
            services.AddTestMicrosoft();
            services.AddTestGoogle();
            using var provider = services.BuildServiceProvider();
            Handler = new(Queue, Safety, accounts, Binder, provider.GetRequiredService<ConnectedAccountScopes>(), Clock,
                NullLogger<CalendarChangeJobHandler>.Instance);
        }

        /// <summary>
        /// Grants <paramref name="connection"/> <paramref name="capabilities"/> from <paramref name="kind"/>'s provider and
        /// binds its account with <paramref name="feature"/> as its calendar writes, if any.
        /// </summary>
        public void Bind(CalendarConnection connection, AccountProviderKind kind, ICalendarWriteFeature? feature,
            ConnectedAccountCapabilities capabilities = MailAndCalendar, bool denied = false)
        {
            var grant = new AccountGrant(connection.Alias, kind.Id, $"test-{connection.Alias}", connection.Revision,
                new("test-access", "test-refresh", Clock.GetUtcNow().AddHours(1), "test-client"), [],
                Capabilities: capabilities);
            _grants[connection.Alias] = grant;
            _accounts.GetGrantAsync(connection.Alias, Arg.Any<CancellationToken>()).Returns(grant);
            var features = new FeatureCollection();
            if (feature is not null)
            {
                features.Set(feature);
            }
            if (denied)
            {
                features.Set(new AccountFeatureDenials(new HashSet<Type> { typeof(ICalendarWriteFeature) }));
            }
            Binder.BindAsync(_grants[connection.Alias], Arg.Any<CancellationToken>()).Returns(new TayOs.Services.ConnectedAccount(connection.Alias,
                kind, $"{connection.Alias} account", new ReadOnlyFeatureCollection(features), new CancellationChangeToken(CancellationToken.None)));
        }

        public Task<JobOutcome> ApplyAsync(CancellationToken ct = default) => Handler.RunAsync(
            new("Calendar", "Apply", null) { CalendarPreviewId = Preview.Id },
            new WorkerJobExecution(Preview with { Kind = CalendarJobKinds.ApplyCalendarChanges, Id = Guid.NewGuid(), Status = WorkItemStatus.Running }, Leases), ct);
    }

    private sealed class SyntheticOutlook : ICalendarWriteFeature
    {
        public CalendarChangeSet Changes { get; set; } = new("Destination", "Source",
            [new("1", "Add", "First", "date"), new("2", "Add", "Second", "date"), new("3", "Add", "Third", "date")], []);
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public IAsyncDisposable Guard { get; } = Substitute.For<IAsyncDisposable>();
        public Func<Exception?>? AfterWrite { get; set; }

        public ICalendarWriteFeature? LastSource { get; private set; }

        public Task<CalendarChangeSet> PreviewAsync(CalendarChangeRequest request, ICalendarWriteFeature? source, CancellationToken ct)
        {
            LastSource = source;
            Reads++;
            return Task.FromResult(Changes);
        }

        public async Task<string?> ApplyAsync(CalendarSelection destination, CalendarChange change,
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
