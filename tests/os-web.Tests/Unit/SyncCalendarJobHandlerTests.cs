using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class SyncCalendarJobHandlerTests
{
    [Theory]
    [InlineData(nameof(IOutlookCalendarProvider), "GET", HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData(nameof(IGoogleCalendarProvider), "GET", HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData(nameof(IOutlookCalendarProvider), "GET", HttpStatusCode.TooManyRequests, 1)]
    [InlineData(nameof(IOutlookCalendarProvider), "POST", HttpStatusCode.ServiceUnavailable, 1)]
    [InlineData(nameof(IOutlookCalendarChanges), "GET", HttpStatusCode.ServiceUnavailable, 1)]
    [InlineData(nameof(IOutlookCalendarChanges), "PATCH", HttpStatusCode.ServiceUnavailable, 1)]
    [InlineData(SyncCalendarJobHandler.GrantRefreshClientName, "POST", HttpStatusCode.ServiceUnavailable, 1)]
    public async Task OnlySafeCalendarReadsRetryTransientFailures(string name, string method, HttpStatusCode status, int attempts)
    {
        var calls = 0;
        var services = new ServiceCollection();
        SyncCalendarJobHandler.Register(services);
        CalendarChangeJobHandler.Register(services);
        services.AddSingleton(new ConnectedAccountSettings(_ => null));
        services.AddSingleton(Substitute.For<IDelegatedTokenRefresher>());
        services.AddSingleton(TimeProvider.System);
        services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new ScriptedTransport(
            () => Interlocked.Increment(ref calls) == 1 ? status : HttpStatusCode.OK));
        services.PostConfigureAll<HttpStandardResilienceOptions>(options =>
        {
            options.Retry.Delay = TimeSpan.Zero;
            options.Retry.UseJitter = false;
        });
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        _ = scope.ServiceProvider.GetRequiredService<IOutlookCalendarProvider>();
        _ = scope.ServiceProvider.GetRequiredService<IGoogleCalendarProvider>();
        _ = scope.ServiceProvider.GetRequiredService<IOutlookCalendarChanges>();
        using var client = name == SyncCalendarJobHandler.GrantRefreshClientName
            ? scope.ServiceProvider.GetRequiredKeyedService<HttpClient>(name)
            : provider.GetRequiredService<IHttpClientFactory>().CreateClient(name);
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
    public async Task RefreshesAnExpiringGrantAndSavesTheSnapshotForTheSameOwnerAndLease()
    {
        var test = new Harness();
        test.Time.Advance(TimeSpan.FromMinutes(1));
        var calendars = new[] { new OutlookCalendar("sample", "Synthetic calendar", []) };
        test.Provider.RefreshGrantAsync(test.Mailbox, test.Grant.Tokens, default).Returns(test.Refreshed);
        test.Provider.ReadCalendarsAsync(test.Mailbox, test.Refreshed, test.From, test.Until, default).Returns(calendars);

        var outcome = await test.RunAsync();

        Assert.Equal(1, outcome.Result.SuccessfulSteps);
        Received.InOrder(() =>
        {
            _ = test.Accounts.GetGrantAsync(test.Job.OwnerId, test.Grant.ConnectionId, default);
            _ = test.Provider.RefreshGrantAsync(test.Mailbox, test.Grant.Tokens, default);
            _ = test.Store.SaveRefreshedGrantAsync(test.Execution.Lease, test.Grant, test.Refreshed, default);
            _ = test.Provider.ReadCalendarsAsync(test.Mailbox, test.Refreshed, test.From, test.Until, default);
            _ = test.Store.MarkSyncedAsync(test.Execution.Lease, test.Grant, default);
            _ = test.Cache.SetAsync(CacheFeature.Agenda, test.Scope, Arg.Any<string>(),
                Arg.Is<CalendarSnapshot>(s => s.From == test.From && s.Until == test.Until && s.Calendars.SequenceEqual(calendars)),
                CalendarAgendaCache.TimeToLive, default);
            test.Changes.Publish(test.Job.OwnerId, ChangeTopic.Calendar(test.Grant.ConnectionId));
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
        test.Provider.ReadCalendarsAsync(test.Mailbox, test.Grant.Tokens, test.From, test.Until, default)
            .Returns(Array.Empty<OutlookCalendar>());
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
        test.Changes.Received(1).Publish(test.Job.OwnerId, ChangeTopic.Calendar(test.Grant.ConnectionId));
    }

    [Fact]
    public async Task AGrantOrConnectionThatDoesNotBelongToTheOwnerNeverReachesOutlook()
    {
        var test = new Harness();
        var other = new JobExecution(test.Job with { OwnerId = Guid.NewGuid() }, test.Queue);
        test.Accounts.GetGrantAsync(other.OwnerId, test.Grant.ConnectionId, default).Returns((MailboxGrant?)null);

        var reconnect = await Assert.ThrowsAsync<JobReconnectException>(() => test.RunAsync(other));

        Assert.Equal("calendar_reconnect", reconnect.ErrorCode);
        Assert.Empty(test.Provider.ReceivedCalls());
        Assert.Empty(test.Store.ReceivedCalls());
        await test.Accounts.DidNotReceiveWithAnyArgs().BumpCacheGenerationAsync(default, default!, default);
    }

    [Fact]
    public async Task ARejectedValidGrantRefreshesOnceThenRequiresReconnectWithoutOverwritingEvents()
    {
        var test = new Harness();
        test.Provider.RefreshGrantAsync(test.Mailbox, test.Grant.Tokens, default).Returns(test.Refreshed);
        test.Provider.ReadCalendarsAsync(test.Mailbox, Arg.Any<DelegatedTokens>(), test.From, test.Until, default)
            .ThrowsAsync(new EmailProviderException(EmailProviderFailure.ReconnectRequired));

        var error = await Assert.ThrowsAsync<JobReconnectException>(() => test.RunAsync());

        Assert.Equal("calendar_reconnect", error.ErrorCode);
        await test.Provider.Received(1).RefreshGrantAsync(test.Mailbox, test.Grant.Tokens, default);
        await test.Provider.Received(1).ReadCalendarsAsync(test.Mailbox, test.Refreshed, test.From, test.Until, default);
        // The revoked grant's cached agenda becomes unreachable.
        await test.Accounts.Received(1).BumpCacheGenerationAsync(test.Job.OwnerId, test.Grant.ConnectionId, CancellationToken.None);
        await test.Store.DidNotReceiveWithAnyArgs().MarkSyncedAsync(default, default!, default);
        Assert.Empty(test.Cache.ReceivedCalls());
    }

    [Theory]
    [InlineData(nameof(EmailProviderFailure.Throttled), "calendar_throttled")]
    [InlineData(nameof(EmailProviderFailure.Transient), "calendar_unavailable")]
    public async Task TemporaryProviderFailuresRetryWithoutOverwritingEvents(string failure, string code)
    {
        var test = new Harness();
        test.Provider.ReadCalendarsAsync(test.Mailbox, test.Grant.Tokens, test.From, test.Until, default)
            .ThrowsAsync(new EmailProviderException(Enum.Parse<EmailProviderFailure>(failure)));

        var error = await Assert.ThrowsAsync<TransientJobException>(() => test.RunAsync());

        Assert.Equal(code, error.ErrorCode);
        Assert.Empty(test.Store.ReceivedCalls());
        Assert.Empty(test.Cache.ReceivedCalls());
        await test.Accounts.DidNotReceiveWithAnyArgs().BumpCacheGenerationAsync(default, default!, default);
    }

    [Fact]
    public async Task AnHttpFailureLogsTheStatusWithoutTheProviderExceptionMessage()
    {
        var test = new Harness();
        test.Provider.ReadCalendarsAsync(test.Mailbox, test.Grant.Tokens, test.From, test.Until, default)
            .ThrowsAsync(new HttpRequestException("Private provider diagnostics.", null, HttpStatusCode.BadGateway));
        var logs = new JobLogStore(test.Cache, test.Queue, test.Changes, test.Time, NullLogger<JobLogStore>.Instance);
        var job = test.Job with { Attempts = 1 };

        await using (var attempt = logs.StartAttempt(job, default))
        {
            var error = await Assert.ThrowsAsync<TransientJobException>(() => test.RunAsync(new(job, test.Queue, attempt)));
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
            test.Time.Advance(TimeSpan.FromMinutes(1));
        }
        var logs = new JobLogStore(test.Cache, test.Queue, test.Changes, test.Time, NullLogger<JobLogStore>.Instance);
        var job = test.Job with { Attempts = 1 };

        await using (var attempt = logs.StartAttempt(job, default))
        {
            var error = await Assert.ThrowsAsync<JobFailedException>(() => test.RunAsync(new(job, test.Queue, attempt)));
            Assert.Equal("calendar_unreadable", error.ErrorCode);
            Assert.Contains("The cached agenda was kept.", error.Message);
        }

        Assert.Equal(expectedRequests, requests);
        Assert.Empty(test.Store.ReceivedCalls());
        await test.Cache.DidNotReceive().SetAsync(CacheFeature.Agenda, Arg.Any<CacheScope>(), Arg.Any<string>(),
            Arg.Any<CalendarSnapshot>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await test.Accounts.DidNotReceiveWithAnyArgs().BumpCacheGenerationAsync(default, default!, default);
        await test.Cache.Received().SetAsync(CacheFeature.JobLog, CacheScope.Owner(job.OwnerId), Arg.Any<string>(),
            Arg.Is<JobLogEntry[]>(entries => entries.Any(e => e.Message == $"Microsoft returned unreadable data during {stage} at {path}.")
                && entries.All(e => !e.Message.Contains("private-payload-value") && !e.Message.Contains("private-property")
                    && !e.Message.Contains("synthetic-access") && !e.Message.Contains("synthetic-refresh"))), ct: default);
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
        test.Time.Advance(TimeSpan.FromMinutes(1));

        var error = await Assert.ThrowsAsync<JobReconnectException>(() => test.RunAsync());

        Assert.Equal("calendar_reconnect", error.ErrorCode);
        await test.Accounts.Received(1).BumpCacheGenerationAsync(test.Job.OwnerId, test.Grant.ConnectionId, CancellationToken.None);
    }

    [Fact]
    public async Task AGrantChangedDuringRefreshRetriesBeforeReadingOrSavingEvents()
    {
        var test = new Harness();
        test.Time.Advance(TimeSpan.FromMinutes(1));
        test.Provider.RefreshGrantAsync(test.Mailbox, test.Grant.Tokens, default).Returns(test.Refreshed);
        test.Store.SaveRefreshedGrantAsync(test.Execution.Lease, test.Grant, test.Refreshed, default)
            .Returns(CalendarWriteResult.GrantChanged);

        var error = await Assert.ThrowsAsync<TransientJobException>(() => test.RunAsync());

        Assert.Equal("calendar_grant_changed", error.ErrorCode);
        await test.Provider.DidNotReceiveWithAnyArgs().ReadCalendarsAsync(default!, default!, default, default, default);
        await test.Store.DidNotReceiveWithAnyArgs().MarkSyncedAsync(default, default!, default);
        Assert.Empty(test.Cache.ReceivedCalls());
    }

    [Fact]
    public async Task AReplacedConnectionRequiresANewJobAndALostLeaseStopsTheAttempt()
    {
        var test = new Harness();
        test.Store.MarkSyncedAsync(test.Execution.Lease, test.Grant, default)
            .Returns(CalendarWriteResult.ConnectionChanged, CalendarWriteResult.LeaseLost);
        test.Provider.ReadCalendarsAsync(test.Mailbox, test.Grant.Tokens, test.From, test.Until, default)
            .Returns(Array.Empty<OutlookCalendar>());

        var replaced = await Assert.ThrowsAsync<JobFailedException>(() => test.RunAsync());
        Assert.Equal("calendar_connection_changed", replaced.ErrorCode);
        await Assert.ThrowsAsync<OperationCanceledException>(() => test.RunAsync());
        Assert.Empty(test.Cache.ReceivedCalls());
    }

    [Fact]
    public async Task ADisconnectedConnectionNeverReachesOutlookOrTheCache()
    {
        var test = new Harness();
        test.Accounts.GetCacheScopeAsync(test.Job.OwnerId, test.Grant.ConnectionId, default).Returns((CacheScope?)null);

        var error = await Assert.ThrowsAsync<JobFailedException>(() => test.RunAsync());

        Assert.Equal("calendar_connection_changed", error.ErrorCode);
        Assert.Empty(test.Provider.ReceivedCalls());
        Assert.Empty(test.Cache.ReceivedCalls());
    }

    [Fact]
    public async Task AGoogleGrantWithCalendarAccessIsReadByTheGoogleReaderOnly()
    {
        var test = new Harness(ConnectedAccountSettings.Google);
        var calendars = new[] { new OutlookCalendar("primary", "Synthetic Google calendar", []) };
        test.Google.ReadCalendarsAsync(test.Mailbox, test.Grant.Tokens, test.From, test.Until, default).Returns(calendars);

        var outcome = await test.RunAsync();

        Assert.Equal("Google calendars refreshed.", outcome.Message);
        Assert.Empty(test.Outlook.ReceivedCalls());
        await test.Store.Received(1).MarkSyncedAsync(test.Execution.Lease, test.Grant, default);
        _ = test.Cache.Received(1).SetAsync(CacheFeature.Agenda, test.Scope, Arg.Any<string>(),
            Arg.Is<CalendarSnapshot>(s => s.Calendars.SequenceEqual(calendars)), CalendarAgendaCache.TimeToLive, default);
    }

    [Fact]
    public async Task AConnectionWithoutCalendarAccessNeverReachesTheProvider()
    {
        var test = new Harness();
        test.Accounts.GetGrantAsync(test.Job.OwnerId, test.Grant.ConnectionId, default)
            .Returns(test.Grant with { Capabilities = ConnectedAccountCapabilities.Mail });

        var error = await Assert.ThrowsAsync<JobReconnectException>(() => test.RunAsync());

        Assert.Equal("calendar_reconnect", error.ErrorCode);
        Assert.Empty(test.Provider.ReceivedCalls());
        Assert.Empty(test.Cache.ReceivedCalls());
    }

    private sealed class Harness
    {
        private const string GraphClientId = "ca4aef05-12ec-4a74-b1fa-6b18571f6a1a";
        private readonly SyncCalendarJobHandler _handler;
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
        public IJobQueue Queue { get; } = Substitute.For<IJobQueue>();
        public ICalendarSyncStore Store { get; } = Substitute.For<ICalendarSyncStore>();
        public IConnectedAccountStore Accounts { get; } = Substitute.For<IConnectedAccountStore>();
        public IOutlookCalendarProvider Outlook { get; }
        public IGoogleCalendarProvider Google { get; } = Substitute.For<IGoogleCalendarProvider>();
        /// <summary>The reader for <see cref="Grant">'s provider.</summary>
        public ICalendarReader Provider { get; }
        public ISharedCache Cache { get; } = Substitute.For<ISharedCache>();
        public CacheScope Scope { get; }
        public JobSnapshot Job { get; } = new() { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Kind = JobKind.SyncCalendar,
            LeaseToken = Guid.NewGuid(), ConnectionAlias = "synthetic-outlook" };
        public JobExecution Execution { get; }
        public MailboxGrant Grant { get; }
        public DelegatedTokens Refreshed { get; }
        public DateTimeOffset From { get; } = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
        public DateTimeOffset Until { get; } = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        public EmailMailbox Mailbox => new(Job.OwnerId, Grant.ProviderAccountId);
        public IOwnerChangePublisher Changes { get; } = Substitute.For<IOwnerChangePublisher>();

        public Harness(string provider = ConnectedAccountSettings.Graph, HttpClient? graphClient = null)
        {
            Outlook = graphClient is null ? Substitute.For<IOutlookCalendarProvider>() :
                new GraphCalendarProvider(graphClient, graphClient, new ConnectedAccountSettings(key => key switch
                {
                    "GRAPH_CLIENT_ID" => GraphClientId,
                    "GRAPH_CLIENT_SECRET" => "synthetic-secret",
                    "GRAPH_TENANT_ID" => "common",
                    "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://accounts.example.test",
                    _ => null
                }), new DelegatedTokenRefresher(), Time);
            Provider = provider == ConnectedAccountSettings.Google ? Google : Outlook;
            Execution = new(Job, Queue);
            var tokens = new DelegatedTokens("synthetic-access", "synthetic-refresh", Time.GetUtcNow().AddMinutes(2),
                graphClient is null ? "synthetic-client" : GraphClientId);
            Grant = new(Job.ConnectionAlias!, provider, "sample-account", Guid.NewGuid(), tokens, [],
                Capabilities: ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar);
            Refreshed = tokens with { AccessToken = "synthetic-renewed", ExpiresAtUtc = Time.GetUtcNow().AddHours(1) };
            Accounts.GetGrantAsync(Job.OwnerId, Grant.ConnectionId, default).Returns(Grant);
            Scope = CacheScope.Connection(Job.OwnerId, Grant.ConnectionId, 3);
            Accounts.GetCacheScopeAsync(Job.OwnerId, Grant.ConnectionId, default).Returns(Scope);
            Store.MarkSyncedAsync(Execution.Lease, Grant, default).Returns(CalendarWriteResult.Saved);
            Store.SaveRefreshedGrantAsync(Execution.Lease, Grant, Refreshed, default).Returns(CalendarWriteResult.Saved);
            _handler = new(Store, Accounts, Outlook, Google, new CalendarAgendaCache(Cache), Time, NullLogger<SyncCalendarJobHandler>.Instance, Changes);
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
