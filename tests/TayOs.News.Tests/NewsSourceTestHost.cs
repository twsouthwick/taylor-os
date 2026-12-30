using Microsoft.AspNetCore.Http.Features;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Provider.Rss;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Testing.Fakes;

namespace TayOs.News.Tests;

/// <summary>
/// News composed through <c>AddNews()</c> and RSS on <see cref="TayOsTestHost"/>, with in-memory source and refresh
/// stores and scripted HTTP. Each owner opened here gets its own stores and an empty in-memory database for the feed
/// providers' own state. Refreshes run through News's registered job with <see cref="RefreshAsync"/>.
/// </summary>
internal sealed class NewsSourceTestHost : IAsyncDisposable
{
    public const string FeedUrl = "https://feeds.example/feed.xml";

    public const string RssFixture = """
        <rss version="2.0"><channel><title>Synthetic feed</title><link>https://publisher.example/</link><description>Fixture</description></channel></rss>
        """;

    private readonly Dictionary<Guid, Owner> _owners = [];

    public NewsSourceTestHost(Func<HttpRequestMessage, HttpResponseMessage>? respond = null,
        Action<ITayOsBuilder>? configure = null, bool rss = true, bool robots = false, bool realTransport = false)
        : this(respond is null ? null : (request, _) => Task.FromResult(respond(request)), configure, rss, robots, realTransport)
    {
    }

    /// <summary>The host's clock; advance it to pass retry deadlines.</summary>
    public SteppingTimeProvider Clock { get; } = new();

    /// <param name="robots">Passes robots.txt requests to <paramref name="respond"/> instead of answering 404.</param>
    /// <param name="realTransport">Keeps News's real network handler, so no scripted response is used.</param>
    public NewsSourceTestHost(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? respond,
        Action<ITayOsBuilder>? configure = null, bool rss = true, bool robots = false, bool realTransport = false)
    {
        respond ??= (_, _) => Task.FromResult(Rss());
        Http = new((request, ct) => !robots && request.RequestUri!.AbsolutePath == "/robots.txt"
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)) : respond(request, ct));
        Host = new TayOsTestHost()
            .With<TimeProvider>(Clock)
            .With<IUserProviders>(Providers)
            .With<ITransientFailureDetector>(new TransientFailures())
            .With<IAgentWorkflowRuns>(Workflows);
        Host.Configure(tayOs =>
        {
            // AddNews adds its database stores only if no per-owner store is registered first.
            var services = tayOs.Builder.Services;
            services.AddSingleton<Func<ITayOsUser, INewsFeedStore>>(_ => user => _owners[user.Id].Feeds);
            services.AddSingleton<Func<ITayOsUser, INewsOpmlListStore>>(_ => user => _owners[user.Id].Lists);
            services.AddSingleton<Func<ITayOsUser, INewsOpmlSyncStore>>(_ => user => _owners[user.Id].Lists);
            services.AddSingleton<Func<ITayOsUser, INewsFetchCredentials>>(_ => user => _owners[user.Id].Credentials);
            services.AddSingleton<Func<ITayOsUser, INewsRefreshStore>>(_ => user => _owners[user.Id].Refresh);
            services.AddSingleton<Func<ITayOsUser, INewsGroupedDigestStore>>(_ => user => _owners[user.Id].Digests);
            services.AddSingleton<Func<ITayOsUser, INewsPublisherEntries>>(_ => _ => Publishers);
            services.AddSingleton<ILoggerProvider>(Logs);
            if (rss)
                tayOs.AddRss();
            tayOs.AddNews();
            // News's public fetcher uses this named client; scripted responses replace its network handler.
            if (!realTransport)
                services.AddHttpClient("news-public").ConfigurePrimaryHttpMessageHandler(() => Http);
            configure?.Invoke(tayOs);
        });
    }

    public InMemoryNewsPublisherEntries Publishers { get; } = new();

    /// <summary>Agent runs as the digest job sees them: each run uses its workflow's instructions.</summary>
    public WorkflowRuns Workflows { get; } = new();

    /// <summary>Every message logged through the host's loggers.</summary>
    public RecordingLoggerProvider Logs { get; } = new();

    public TayOsTestHost Host { get; }

    public ScriptedHttpHandler Http { get; }

    public static HttpResponseMessage Rss(string document = RssFixture) => new(HttpStatusCode.OK) { Content = new StringContent(document) };

    /// <summary>Opens a new owner with in-memory stores, after <paramref name="seed"/> adds what it already follows.</summary>
    /// <param name="features">Sets user features, such as the owner's chat client, before the owner opens.</param>
    /// <param name="id">The owner's ID, when configuration must name it.</param>
    public async Task<(TayOsTestHost.OpenedUser User, Owner Stores)> OpenAsync(Action<Owner>? seed = null,
        Action<IFeatureCollection>? features = null, Guid? id = null)
    {
        var ownerId = id ?? Guid.NewGuid();
        var feeds = new InMemoryNewsFeedStore(ownerId, Host.Changes);
        var credentials = new InMemoryNewsFetchCredentials();
        var data = new OwnerData(ownerId, Host.Services.GetServices<IDbModelBuilderPlugin>());
        var stores = new Owner(feeds, new InMemoryNewsOpmlListStore(ownerId, Host.Changes, feeds, Clock, data), credentials,
            new InMemoryNewsRefreshStore(ownerId, Host.Changes, feeds, credentials, Clock), new InMemoryNewsGroupedDigestStore());
        _owners[ownerId] = stores;
        seed?.Invoke(stores);
        return (await Host.OpenUserAsync(ownerId, set =>
        {
            set.Set<IUserData>(data);
            features?.Invoke(set);
        }), stores);
    }

    /// <summary>Runs one attempt of News's refresh job for <paramref name="feeds"/> as <paramref name="user"/>.</summary>
    public Task<JobOutcome> RefreshAsync(TayOsTestHost.OpenedUser user, params Guid[] feeds) =>
        RefreshAsync(new Attempt(user), feeds);

    /// <summary>Runs <paramref name="attempt"/> of News's refresh job for <paramref name="feeds"/>.</summary>
    public Task<JobOutcome> RefreshAsync(Attempt attempt, Guid[] feeds, Guid[]? lists = null, CancellationToken ct = default) =>
        RefreshAsync(attempt, JsonSerializer.Serialize(new NewsRefreshPayload(feeds, lists ?? [])), ct);

    /// <summary>Runs <paramref name="attempt"/> of News's refresh job with a saved <paramref name="payload"/>.</summary>
    public Task<JobOutcome> RefreshAsync(Attempt attempt, string payload, CancellationToken ct = default)
    {
        var job = attempt.User.Services.GetServices<JobRegistration>().Single(registration => registration.Kind == NewsJobKinds.RefreshNews);
        return job.RunAsync(attempt.User.Services.GetRequiredService<IJobHandlerResolver>(), payload, attempt, ct);
    }

    /// <summary>Runs one attempt of News's grouped-digest job as <paramref name="user"/>, through agent runs.</summary>
    public Task<JobOutcome> DigestAsync(TayOsTestHost.OpenedUser user, CancellationToken ct = default)
    {
        var job = user.Services.GetServices<JobRegistration>().Single(registration => registration.Kind == NewsJobKinds.DigestNews);
        return job.RunAsync(user.Services.GetRequiredService<IJobHandlerResolver>(), JsonSerializer.Serialize(Guid.NewGuid()),
            new Attempt(user, kind: NewsJobKinds.DigestNews), ct);
    }

    public ValueTask DisposeAsync()
    {
        Http.Dispose();
        return Host.DisposeAsync();
    }

    /// <summary>The owners' provider choices; every provider is enabled unless a test reconfigures it.</summary>
    public IUserProviders Providers { get; } = AllProvidersEnabled();

    private static IUserProviders AllProvidersEnabled()
    {
        var providers = Substitute.For<IUserProviders>();
        providers.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        return providers;
    }

    public sealed record Owner(InMemoryNewsFeedStore Feeds, InMemoryNewsOpmlListStore Lists, InMemoryNewsFetchCredentials Credentials,
        InMemoryNewsRefreshStore Refresh, InMemoryNewsGroupedDigestStore Digests);

    /// <summary>
    /// Runs each admitted workflow step with its built-in instructions. <see cref="Authorize"/> stands in for the agent
    /// run's approval check, which the step calls before reading and again before dispatch and publication.
    /// </summary>
    public sealed class WorkflowRuns : IAgentWorkflowRuns
    {
        private int _authorizations;

        public Func<int, CancellationToken, Task> Authorize { get; set; } = (_, _) => Task.CompletedTask;

        public Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, AgentWorkflow workflow, TabWorkRequest request,
            TayOsDbContextBase db, CancellationToken ct) => throw new NotSupportedException("Tests run admitted jobs.");

        public Task<JobOutcome> RunAsync(AgentWorkflow workflow, Guid snapshotId, JobContext context, AgentWorkflowStep step,
            CancellationToken ct) => step(workflow.Definition.Instructions, context,
                token => Authorize(Interlocked.Increment(ref _authorizations), token), ct);
    }

    /// <summary>
    /// Starts at the wall clock and moves only when advanced, firing timers such as request deadlines as it does, but
    /// steps the timestamp an hour on each read, so the fetcher's per-origin request spacing never waits. Set
    /// <see cref="Spaced"/> to keep the timestamp on the clock instead, so spacing waits until the clock is advanced.
    /// </summary>
    public sealed class SteppingTimeProvider : TimeProvider
    {
        // A whole second, so HTTP dates such as an absolute Retry-After land exactly on the clock.
        private readonly FakeTimeProvider _timers = new(DateTimeOffset.FromUnixTimeSeconds(System.GetUtcNow().ToUnixTimeSeconds()));
        private long _timestamp;

        /// <summary>Keeps timestamps on the clock, so request spacing waits for <see cref="Advance"/>. Set it before use.</summary>
        public bool Spaced { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _timers.GetUtcNow();

        public override long GetTimestamp() => Spaced
            ? _timers.GetUtcNow().UtcTicks
            : Interlocked.Add(ref _timestamp, TimestampFrequency * 3600);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _timers.CreateTimer(callback, state, dueTime, period);

        public void Advance(TimeSpan by) => _timers.Advance(by);
    }

    /// <summary>A database failure a retry can fix, as the platform's detector classifies it.</summary>
    internal sealed class SyntheticDatabaseOutage() : Exception("Synthetic database outage.");

    private sealed class TransientFailures : ITransientFailureDetector
    {
        public bool IsTransient(Exception? exception) => exception is SyntheticDatabaseOutage;
    }

    /// <summary>One attempt of a refresh job that records its checkpoints.</summary>
    internal sealed class Attempt(TayOsTestHost.OpenedUser user, Guid? jobId = null, Guid? executionId = null, JobKind? kind = null)
        : JobContext(Info(user.Id, jobId ?? Guid.NewGuid(), executionId ?? Guid.NewGuid(), kind ?? NewsJobKinds.RefreshNews),
            user, JobConnection.None, 0, 0, null)
    {
        private readonly ConcurrentQueue<(int Checkpoint, int Progress, JobResult Result)> _checkpoints = new();

        public new TayOsTestHost.OpenedUser User => user;

        public IReadOnlyCollection<(int Checkpoint, int Progress, JobResult Result)> Checkpoints => _checkpoints;

        public override JobResult? PartialResult => null;

        protected override Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken)
        {
            _checkpoints.Enqueue((checkpoint, progress, partialResult));
            return Task.FromResult(true);
        }

        private static JobInfo Info(Guid owner, Guid jobId, Guid executionId, JobKind kind) =>
            new(jobId, executionId, kind, 1, null, new(owner, jobId, Guid.NewGuid()));
    }

    internal sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyCollection<string> Messages => _messages;

        public ILogger CreateLogger(string categoryName) => new Logger(_messages);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Enqueue(formatter(state, exception) + " " + exception);
        }
    }

    /// <summary>An owner's empty in-memory database, with the model the registered plugins build.</summary>
    private sealed class OwnerData(Guid owner, IEnumerable<IDbModelBuilderPlugin> plugins) : IUserData
    {
        private readonly DbContextOptions _options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase($"news-test-{owner:N}")
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .ReplaceService<IDbContextTransactionManager, OwnerTransactions>()
            .UseModelPlugins(plugins)
            .Options;

        public Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken ct) =>
            Task.FromResult<TayOsDbContextBase>(new OwnerContext(_options, owner));
    }

    /// <summary>
    /// Reports the open transaction, which the in-memory provider doesn't, so feed providers that stage state only
    /// inside the store's transaction work. Changes are still saved immediately and aren't rolled back.
    /// </summary>
    private sealed class OwnerTransactions : IDbContextTransactionManager
    {
        public IDbContextTransaction? CurrentTransaction { get; private set; }

        public IDbContextTransaction BeginTransaction() =>
            CurrentTransaction = CurrentTransaction is null ? new Transaction(this)
                : throw new InvalidOperationException("A transaction is already open.");

        public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(BeginTransaction());

        public void CommitTransaction() => CurrentTransaction = null;

        public Task CommitTransactionAsync(CancellationToken cancellationToken = default)
        {
            CommitTransaction();
            return Task.CompletedTask;
        }

        public void RollbackTransaction() => CurrentTransaction = null;

        public Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
        {
            RollbackTransaction();
            return Task.CompletedTask;
        }

        public void ResetState() => CurrentTransaction = null;

        public Task ResetStateAsync(CancellationToken cancellationToken = default)
        {
            ResetState();
            return Task.CompletedTask;
        }

        private sealed class Transaction(OwnerTransactions owner) : IDbContextTransaction
        {
            public Guid TransactionId { get; } = Guid.NewGuid();

            public void Commit() => End();

            public Task CommitAsync(CancellationToken cancellationToken = default) => End(Task.CompletedTask);

            public void Rollback() => End();

            public Task RollbackAsync(CancellationToken cancellationToken = default) => End(Task.CompletedTask);

            public void Dispose() => End();

            public ValueTask DisposeAsync() => End(ValueTask.CompletedTask);

            private T End<T>(T result)
            {
                End();
                return result;
            }

            private void End()
            {
                if (owner.CurrentTransaction == this)
                    owner.CurrentTransaction = null;
            }
        }
    }

    private sealed class OwnerContext : TayOsDbContextBase
    {
        public OwnerContext(DbContextOptions options, Guid owner) : base(options) => BindOwner(owner);

        // Plugin entities reference the owners table, so map it as the platform does.
        protected override void ConfigurePlatform(ModelBuilder modelBuilder)
        {
            var owners = modelBuilder.SharedTypeEntity<Dictionary<string, object>>(PlatformTables.Owners);
            owners.ToTable(PlatformTables.Owners);
            owners.IndexerProperty<Guid>("Id");
            owners.HasKey("Id");
        }

        public override Task LockOwnerAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
