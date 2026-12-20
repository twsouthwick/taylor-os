using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class SyncCalendarJobHandlerTests
{
    [Theory]
    [InlineData(TestAccountProviders.GraphCalendarClient, "GET", HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData(TestAccountProviders.GoogleCalendarClient, "GET", HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData(TestAccountProviders.GraphCalendarClient, "GET", HttpStatusCode.TooManyRequests, 1)]
    [InlineData(TestAccountProviders.GraphCalendarClient, "POST", HttpStatusCode.ServiceUnavailable, 1)]
    [InlineData(TestAccountProviders.GraphCalendarWriteClient, "GET", HttpStatusCode.ServiceUnavailable, 1)]
    [InlineData(TestAccountProviders.GraphCalendarWriteClient, "PATCH", HttpStatusCode.ServiceUnavailable, 1)]
    public async Task OnlySafeCalendarReadsRetryTransientFailures(string name, string method, HttpStatusCode status, int attempts)
    {
        var calls = 0;
        var builder = WebApplication.CreateBuilder();
        builder.RegisterTestAccountProviders();
        var services = builder.Services;
        SyncCalendarJobHandler.Register(services);
        CalendarChangeJobHandler.Register(services);
        builder.AddConnectedAccounts(key => key switch
        {
            "GRAPH_CLIENT_ID" => GraphClientId,
            "GRAPH_CLIENT_SECRET" => "synthetic-secret",
            "GRAPH_TENANT_ID" => "common",
            "GOOGLE_CLIENT_ID" => "synthetic.apps.googleusercontent.com",
            "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
            "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://accounts.example.test",
            _ => null
        });
        services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new ScriptedTransport(
            () => Interlocked.Increment(ref calls) == 1 ? status : HttpStatusCode.OK));
        services.PostConfigureAll<HttpStandardResilienceOptions>(options =>
        {
            options.Retry.Delay = TimeSpan.Zero;
            options.Retry.UseJitter = false;
        });
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        using var request = new HttpRequestMessage(new HttpMethod(method), "https://calendar.example.test/");
        using var response = await client.SendAsync(request);

        Assert.Equal(attempts, calls);
        Assert.Equal(attempts == 1 ? status : HttpStatusCode.OK, response.StatusCode);
    }

    private sealed class ScriptedTransport(Func<HttpStatusCode> status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status()) { RequestMessage = request });
    }

    [Fact]
    public async Task ReadsTheAccountsCalendarsAndSavesTheSnapshotForTheSameOwnerAndLease()
    {
        var test = new Harness();
        var calendars = new[] { new ProviderCalendar("sample", "Synthetic calendar", []) };
        test.Calendar.ReadCalendarsAsync(test.From, test.Until, default).Returns(calendars);

        var outcome = await test.RunAsync();

        Assert.Equal(1, outcome.Result.SuccessfulSteps);
        Assert.Equal("Outlook calendars refreshed.", outcome.Message);
        Received.InOrder(() =>
        {
            _ = test.Accounts.GetGrantAsync(test.Grant.ConnectionId, default);
            _ = test.Binder.BindAsync(test.Grant, Arg.Any<CancellationToken>());
            _ = test.Calendar.ReadCalendarsAsync(test.From, test.Until, default);
            _ = test.Store.MarkSyncedAsync(test.Execution.Lease, test.Grant, default);
            _ = test.Cache.SetAsync(CacheFeature.Agenda, test.Scope, Arg.Any<string>(),
                Arg.Is<CalendarSnapshot>(s => s.From == test.From && s.Until == test.Until && s.Calendars.SequenceEqual(calendars)),
                CalendarAgendaCache.TimeToLive, default);
            test.Changes.Publish(test.Job.OwnerId, CalendarChangeTopics.Calendar(test.Grant.ConnectionId));
        });
    }

    [Fact]
    public async Task CalendarChangeWaitsForTheSyncCommitAndCachedSnapshot()
    {
        var test = new Harness();
        var commit = new TaskCompletionSource<CalendarWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cacheSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdog = TimeSpan.FromSeconds(5);
        test.Calendar.ReadCalendarsAsync(test.From, test.Until, default).Returns(Array.Empty<ProviderCalendar>());
        test.Store.MarkSyncedAsync(test.Execution.Lease, test.Grant, default).Returns(commit.Task);
        test.Cache.SetAsync(CacheFeature.Agenda, test.Scope, Arg.Any<string>(), Arg.Any<CalendarSnapshot>(),
            CalendarAgendaCache.TimeToLive, default).Returns(_ =>
            {
                cacheStarted.SetResult();
                return new ValueTask(cacheSaved.Task);
            });

        var run = test.RunAsync();
        test.Changes.DidNotReceiveWithAnyArgs().Publish(default, default!);
        commit.SetResult(CalendarWriteResult.Saved);
        await cacheStarted.Task.WaitAsync(watchdog);
        test.Changes.DidNotReceiveWithAnyArgs().Publish(default, default!);
        cacheSaved.SetResult();
        await run.WaitAsync(watchdog);
        test.Changes.Received(1).Publish(test.Job.OwnerId, CalendarChangeTopics.Calendar(test.Grant.ConnectionId));
    }

    [Fact]
    public async Task AGrantOrConnectionThatDoesNotBelongToTheOwnerNeverReachesTheProvider()
    {
        // The account store is scoped to the job's user, so another owner's connection isn't found.
        var test = new Harness();
        var other = new WorkerJobExecution(test.Job with { OwnerId = Guid.NewGuid() }, test.Queue);
        test.Accounts.GetGrantAsync(test.Grant.ConnectionId, default).Returns((AccountGrant?)null);

        var reconnect = await Assert.ThrowsAsync<JobReconnectException>(() => test.RunAsync(other));

        Assert.Equal("calendar_reconnect", reconnect.ErrorCode);
        Assert.Empty(test.Binder.ReceivedCalls());
        Assert.Empty(test.Calendar.ReceivedCalls());
        Assert.Empty(test.Store.ReceivedCalls());
        await test.Accounts.DidNotReceiveWithAnyArgs().BumpCacheGenerationAsync(default!, default);
    }

    [Fact]
    public async Task ARejectedGrantRequiresReconnectWithoutOverwritingEvents()
    {
        var test = new Harness();
        // The account has already refreshed the rejected token once and read again.
        test.Calendar.ReadCalendarsAsync(test.From, test.Until, default)
            .ThrowsAsync(new AccountProviderException(AccountProviderFailure.ReconnectRequired));

        var error = await Assert.ThrowsAsync<JobReconnectException>(() => test.RunAsync());

        Assert.Equal("calendar_reconnect", error.ErrorCode);
        // The revoked grant's cached agenda becomes unreachable.
        await test.Accounts.Received(1).BumpCacheGenerationAsync(test.Grant.ConnectionId, CancellationToken.None);
        await test.Store.DidNotReceiveWithAnyArgs().MarkSyncedAsync(default, default!, default);
        Assert.Empty(test.Cache.ReceivedCalls());
    }

    [Theory]
    [InlineData(nameof(AccountProviderFailure.Throttled), "calendar_throttled")]
    [InlineData(nameof(AccountProviderFailure.Transient), "calendar_unavailable")]
    public async Task TemporaryProviderFailuresRetryWithoutOverwritingEvents(string failure, string code)
    {
        var test = new Harness();
        test.Calendar.ReadCalendarsAsync(test.From, test.Until, default)
            .ThrowsAsync(new AccountProviderException(Enum.Parse<AccountProviderFailure>(failure)));

        var error = await Assert.ThrowsAsync<TransientJobException>(() => test.RunAsync());

        Assert.Equal(code, error.ErrorCode);
        Assert.Empty(test.Store.ReceivedCalls());
        Assert.Empty(test.Cache.ReceivedCalls());
        await test.Accounts.DidNotReceiveWithAnyArgs().BumpCacheGenerationAsync(default!, default);
    }

    [Fact]
    public async Task AnHttpFailureLogsTheStatusWithoutTheProviderExceptionMessage()
    {
        var test = new Harness();
        test.Calendar.ReadCalendarsAsync(test.From, test.Until, default)
            .ThrowsAsync(new HttpRequestException("Private provider diagnostics.", null, HttpStatusCode.BadGateway));
        var logs = new JobLogStore(test.Cache, Substitute.For<IJobQueue>(), test.Changes, test.Time, NullLogger<JobLogStore>.Instance);
        var job = test.Job with { Attempts = 1 };

        await using (var attempt = logs.StartAttempt(job, default))
        {
            var error = await Assert.ThrowsAsync<TransientJobException>(() => test.RunAsync(new WorkerJobExecution(job, test.Queue, attempt)));
            Assert.Equal("calendar_unavailable", error.ErrorCode);
        }

        await test.Cache.Received().SetAsync(CacheFeature.JobLog, CacheScope.Owner(job.OwnerId), Arg.Any<string>(),
            Arg.Is<JobLogEntry[]>(entries => entries.Any(e => e.Message == "Microsoft returned HTTP 502.")
                && entries.All(e => !e.Message.Contains("Private provider diagnostics."))), ct: default);
    }

    [Theory]
    [InlineData("token", """{"access_token":"private-payload-value","private-property":""", "$", 1)]
    [InlineData("token", """{"access_token":null,"expires_in":3600,"token_type":"Bearer"}""", "$.access_token", 1)]
    [InlineData("token", """{"access_token":"private-payload-value","expires_in":{},"token_type":"Bearer"}""", "$.expires_in", 1)]
    [InlineData("token", """{"access_token":"private-payload-value","expires_in":3600,"token_type":null}""", "$.token_type", 1)]
    [InlineData("calendar list", """{"value":[{"id":"private-payload-value","name":null}]}""", "$.value[*].name", 1)]
    [InlineData("events", """
        {"value":[{"id":"event","subject":"private-payload-value",
          "start":{"timeZone":"UTC","dateTime":"private-payload-value"}}]}
        """, "$.value[*].start.dateTime", 2)]
    public async Task UnreadableOutlookResponsesFailWithoutRetryingOrLoggingProviderData(
        string stage, string response, string path, int expectedRequests)
    {
        var requests = 0;
        using var client = new HttpClient(new StubTransport(request =>
        {
            requests++;
            if (stage == "token")
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                return response;
            }
            if (request.RequestUri!.AbsolutePath == "/v1.0/me/calendars" && stage == "events")
            {
                return """{"value":[{"id":"cal","name":"Personal"}]}""";
            }
            return response;
        }));
        var test = new Harness(graphClient: client);
        if (stage == "token")
        {
            test.Time.Advance(TimeSpan.FromMinutes(59));
        }
        var logs = new JobLogStore(test.Cache, Substitute.For<IJobQueue>(), test.Changes, test.Time, NullLogger<JobLogStore>.Instance);
        var job = test.Job with { Attempts = 1 };

        await using (var attempt = logs.StartAttempt(job, default))
        {
            var error = await Assert.ThrowsAsync<JobFailedException>(() => test.RunAsync(new WorkerJobExecution(job, test.Queue, attempt)));
            Assert.Equal("calendar_unreadable", error.ErrorCode);
            Assert.Contains("The cached agenda was kept.", error.Message);
        }

        Assert.Equal(expectedRequests, requests);
        Assert.Empty(test.Store.ReceivedCalls());
        await test.Cache.DidNotReceive().SetAsync(CacheFeature.Agenda, Arg.Any<CacheScope>(), Arg.Any<string>(),
            Arg.Any<CalendarSnapshot>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await test.Accounts.DidNotReceiveWithAnyArgs().BumpCacheGenerationAsync(default!, default);
        await test.Cache.Received().SetAsync(CacheFeature.JobLog, CacheScope.Owner(job.OwnerId), Arg.Any<string>(),
            Arg.Is<JobLogEntry[]>(entries => entries.Any(e => e.Message == $"Microsoft returned unreadable data during {stage} at {path}.")
                && entries.All(e => !e.Message.Contains("private-payload-value") && !e.Message.Contains("private-property")
                    && !e.Message.Contains("synthetic-access") && !e.Message.Contains("synthetic-refresh"))), ct: default);
    }

    [Fact]
    public async Task RejectedOutlookContinuationLogsTheFullLinkAndKeepsTheCachedAgenda()
    {
        const string link = "https://graph.microsoft.com/v1.0/me/calendars/other/calendarView?%24skiptoken=test%2Bvalue";
        var requests = 0;
        using var client = new HttpClient(new StubTransport(request =>
        {
            requests++;
            return request.RequestUri!.AbsolutePath == "/v1.0/me/calendars"
                ? """{"value":[{"id":"cal","name":"Personal"}]}"""
                : $$"""{"value":[],"@odata.nextLink":"{{link}}"}""";
        }));
        var test = new Harness(graphClient: client);
        var logs = new JobLogStore(test.Cache, Substitute.For<IJobQueue>(), test.Changes, test.Time, NullLogger<JobLogStore>.Instance);
        var job = test.Job with { Attempts = 1 };

        await using (var attempt = logs.StartAttempt(job, default))
        {
            var error = await Assert.ThrowsAsync<JobFailedException>(() => test.RunAsync(new WorkerJobExecution(job, test.Queue, attempt)));
            Assert.Equal("calendar_unreadable", error.ErrorCode);
        }

        Assert.Equal(2, requests);
        Assert.Empty(test.Store.ReceivedCalls());
        await test.Cache.Received().SetAsync(CacheFeature.JobLog, CacheScope.Owner(job.OwnerId), Arg.Any<string>(),
            Arg.Is<JobLogEntry[]>(entries => entries.Any(e => e.Message.StartsWith(
                $"Rejected continuation: the link doesn't match the request path. Link: {link} Request: https://graph.microsoft.com/v1.0/me/calendars/cal/calendarView?",
                StringComparison.Ordinal))), ct: default);
    }

    [Fact]
    public async Task ARejectedOutlookTokenStillRequiresReconnect()
    {
        using var client = new HttpClient(new StubTransport(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            return """{"error":"invalid_grant"}""";
        }, HttpStatusCode.BadRequest));
        var test = new Harness(graphClient: client);
        test.Time.Advance(TimeSpan.FromMinutes(59));

        var error = await Assert.ThrowsAsync<JobReconnectException>(() => test.RunAsync());

        Assert.Equal("calendar_reconnect", error.ErrorCode);
        await test.Accounts.Received(1).BumpCacheGenerationAsync(test.Grant.ConnectionId, CancellationToken.None);
    }

    [Fact]
    public async Task AReplacedConnectionRequiresANewJobAndALostLeaseStopsTheAttempt()
    {
        var test = new Harness();
        test.Store.MarkSyncedAsync(test.Execution.Lease, test.Grant, default)
            .Returns(CalendarWriteResult.ConnectionChanged, CalendarWriteResult.LeaseLost);
        test.Calendar.ReadCalendarsAsync(test.From, test.Until, default).Returns(Array.Empty<ProviderCalendar>());

        var replaced = await Assert.ThrowsAsync<JobFailedException>(() => test.RunAsync());
        Assert.Equal("calendar_connection_changed", replaced.ErrorCode);
        await Assert.ThrowsAsync<OperationCanceledException>(() => test.RunAsync());
        Assert.Empty(test.Cache.ReceivedCalls());
    }

    [Fact]
    public async Task ADisconnectedConnectionNeverReachesTheProviderOrTheCache()
    {
        var test = new Harness();
        test.Accounts.GetCacheScopeAsync(test.Grant.ConnectionId, default).Returns((CacheScope?)null);

        var error = await Assert.ThrowsAsync<JobFailedException>(() => test.RunAsync());

        Assert.Equal("calendar_connection_changed", error.ErrorCode);
        Assert.Empty(test.Calendar.ReceivedCalls());
        Assert.Empty(test.Cache.ReceivedCalls());
    }

    [Fact]
    public async Task AGoogleAccountIsReadThroughItsOwnCalendarFeatureAndLabel()
    {
        var test = new Harness(ConnectedAccountSettings.Google);
        var calendars = new[] { new ProviderCalendar("primary", "Synthetic Google calendar", []) };
        test.Calendar.ReadCalendarsAsync(test.From, test.Until, default).Returns(calendars);

        var outcome = await test.RunAsync();

        Assert.Equal("Google calendars refreshed.", outcome.Message);
        await test.Store.Received(1).MarkSyncedAsync(test.Execution.Lease, test.Grant, default);
        _ = test.Cache.Received(1).SetAsync(CacheFeature.Agenda, test.Scope, Arg.Any<string>(),
            Arg.Is<CalendarSnapshot>(s => s.Calendars.SequenceEqual(calendars)), CalendarAgendaCache.TimeToLive, default);
    }

    [Fact]
    public async Task AnAccountWithoutTheCalendarFeatureNeedsAReconnectAndKeepsItsAgenda()
    {
        var test = new Harness();
        test.Binder.BindAsync(test.Grant, Arg.Any<CancellationToken>()).Returns(test.Account(withCalendar: false));

        var error = await Assert.ThrowsAsync<JobReconnectException>(() => test.RunAsync());

        Assert.Equal("calendar_reconnect", error.ErrorCode);
        Assert.Empty(test.Calendar.ReceivedCalls());
        Assert.Empty(test.Store.ReceivedCalls());
        Assert.Empty(test.Cache.ReceivedCalls());
        await test.Accounts.DidNotReceiveWithAnyArgs().GetCacheScopeAsync(default!, default);
    }

    [Fact]
    public async Task ACalendarGrantWhoseProviderIsNotConfiguredRequiresReconnectAndDropsItsAgenda()
    {
        var test = new Harness();
        test.Binder.BindAsync(test.Grant, Arg.Any<CancellationToken>()).Returns((IConnectedAccount?)null);

        var error = await Assert.ThrowsAsync<JobReconnectException>(() => test.RunAsync());

        Assert.Equal("calendar_reconnect", error.ErrorCode);
        Assert.Empty(test.Calendar.ReceivedCalls());
        Assert.Empty(test.Store.ReceivedCalls());
        await test.Accounts.Received(1).BumpCacheGenerationAsync(test.Grant.ConnectionId, CancellationToken.None);
    }

    [Fact]
    public async Task AGrantWithoutCalendarAccessIsNeverBoundOrSentToTheProvider()
    {
        var requests = 0;
        using var client = new HttpClient(new StubTransport(_ =>
        {
            requests++;
            return "{}";
        }));
        var test = new Harness(graphClient: client, capabilities: ConnectedAccountCapabilities.Mail);

        var error = await Assert.ThrowsAsync<JobReconnectException>(() => test.RunAsync());

        Assert.Equal("calendar_reconnect", error.ErrorCode);
        Assert.Equal(0, requests);
        Assert.Empty(test.Cache.ReceivedCalls());
    }

    private const string GraphClientId = "ca4aef05-12ec-4a74-b1fa-6b18571f6a1a";

    private sealed class Harness
    {
        private readonly SyncCalendarJobHandler _handler;
        private readonly AccountProviderKind _kind;
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
        public IJobLeaseStore Queue { get; } = Substitute.For<IJobLeaseStore>();
        public ICalendarSyncStore Store { get; } = Substitute.For<ICalendarSyncStore>();
        public IConnectedAccountStore Accounts { get; } = Substitute.For<IConnectedAccountStore>();
        /// <summary>A substitute binder, or the real resolver when the harness reads through a Graph HTTP stub.</summary>
        public IConnectedAccountBinder Binder { get; }
        /// <summary>The bound account's calendar reads, when <see cref="Binder"/> is a substitute.</summary>
        public ICalendarReadFeature Calendar { get; } = Substitute.For<ICalendarReadFeature>();
        public ISharedCache Cache { get; } = Substitute.For<ISharedCache>();
        public CacheScope Scope { get; }
        public JobSnapshot Job { get; } = new() { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Kind = CalendarJobKinds.SyncCalendar,
            LeaseToken = Guid.NewGuid(), ConnectionAlias = "synthetic-outlook" };
        public JobExecution Execution { get; }
        public AccountGrant Grant { get; }
        public DateTimeOffset From { get; } = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
        public DateTimeOffset Until { get; } = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        public IOwnerChangePublisher Changes { get; } = Substitute.For<IOwnerChangePublisher>();

        public Harness(string provider = ConnectedAccountSettings.Graph, HttpClient? graphClient = null,
            ConnectedAccountCapabilities capabilities = ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar)
        {
            _kind = TestAccountProviders.Settings().Kind(provider)!;
            Execution = new WorkerJobExecution(Job, Queue);
            var tokens = new DelegatedTokens("synthetic-access", "synthetic-refresh", Time.GetUtcNow().AddHours(1),
                graphClient is null ? "synthetic-client" : GraphClientId);
            Grant = new(Job.ConnectionAlias!, provider, "sample-account", Guid.NewGuid(), tokens, [], Capabilities: capabilities);
            Accounts.GetGrantAsync(Grant.ConnectionId, default).Returns(Grant);
            Scope = CacheScope.Connection(Job.OwnerId, Grant.ConnectionId, 3);
            Accounts.GetCacheScopeAsync(Grant.ConnectionId, default).Returns(Scope);
            Store.MarkSyncedAsync(Execution.Lease, Grant, default).Returns(CalendarWriteResult.Saved);
            if (graphClient is null)
            {
                Binder = Substitute.For<IConnectedAccountBinder>();
                Binder.BindAsync(default!, default).ReturnsForAnyArgs((IConnectedAccount?)null);
                Binder.BindAsync(Grant, Arg.Any<CancellationToken>()).Returns(Account(withCalendar: true));
            }
            else
            {
                var settings = TestAccountProviders.Settings(key => key switch
                {
                    "GRAPH_CLIENT_ID" => GraphClientId,
                    "GRAPH_CLIENT_SECRET" => "synthetic-secret",
                    "GRAPH_TENANT_ID" => "common",
                    "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://accounts.example.test",
                    _ => null
                });
                var http = Substitute.For<IHttpClientFactory>();
                http.CreateClient(Arg.Any<string>()).Returns(graphClient);
                var services = new ServiceCollection().AddOptions().AddSingleton<ConnectedAccountScopes>()
                    .AddSingleton<TimeProvider>(Time);
                services.AddTestMicrosoft();
                services.AddSingleton(http);
                var built = services.BuildServiceProvider();
                Binder = new ConnectedAccountResolver(Accounts, settings, built.GetRequiredService<ConnectedAccountScopes>(),
                    new DelegatedTokenRefresher(), http, built, Time, Substitute.For<IOwnerChanges>(), NullLogger<ConnectedAccountResolver>.Instance);
            }
            _handler = new(Store, Accounts, Binder, new CalendarAgendaCache(Cache), Time,
                NullLogger<SyncCalendarJobHandler>.Instance, Changes);
        }

        public IConnectedAccount Account(bool withCalendar)
        {
            var features = new FeatureCollection();
            if (withCalendar)
            {
                features.Set(Calendar);
            }
            return new TayOs.Services.ConnectedAccount(Grant.ConnectionId, _kind, "Synthetic account", new ReadOnlyFeatureCollection(features),
                new CancellationChangeToken(CancellationToken.None));
        }

        public Task<JobOutcome> RunAsync(JobExecution? execution = null) =>
            _handler.RunAsync(new("Today", "Refresh calendar", null), execution ?? Execution, default);
    }

    private sealed class StubTransport(Func<HttpRequestMessage, string> respond, HttpStatusCode status = HttpStatusCode.OK)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(respond(request), System.Text.Encoding.UTF8, "application/json")
            });
    }
}
