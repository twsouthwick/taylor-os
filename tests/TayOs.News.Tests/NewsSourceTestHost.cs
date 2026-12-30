using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
        Action<ITayOsBuilder>? configure = null, bool rss = true)
        : this(respond is null ? null : (request, _) => Task.FromResult(respond(request)), configure, rss)
    {
    }

    /// <summary>The host's clock; advance it to pass retry deadlines.</summary>
    public SteppingTimeProvider Clock { get; } = new();

    public NewsSourceTestHost(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? respond,
        Action<ITayOsBuilder>? configure = null, bool rss = true)
    {
        respond ??= (_, _) => Task.FromResult(Rss());
        Http = new((request, ct) => request.RequestUri!.AbsolutePath == "/robots.txt"
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)) : respond(request, ct));
        Host = new TayOsTestHost()
            .With<TimeProvider>(Clock)
            .With<INewsPublisherEntries>(Publishers)
            .With<IUserProviders>(AllProvidersEnabled())
            .With<ITransientFailureDetector>(new TransientFailures());
        Host.Configure(tayOs =>
        {
            // AddNews adds its database stores only if no per-owner store is registered first.
            var services = tayOs.Builder.Services;
            services.AddSingleton<Func<ITayOsUser, INewsFeedStore>>(_ => user => _owners[user.Id].Feeds);
            services.AddSingleton<Func<ITayOsUser, INewsOpmlListStore>>(_ => user => _owners[user.Id].Lists);
            services.AddSingleton<Func<ITayOsUser, INewsFetchCredentials>>(_ => user => _owners[user.Id].Credentials);
            services.AddSingleton<Func<ITayOsUser, INewsRefreshStore>>(_ => user => _owners[user.Id].Refresh);
            services.AddSingleton<ILoggerProvider>(Logs);
            if (rss)
                tayOs.AddRss();
#pragma warning disable CS0436
            // This project still compiles News's source and also gets TayOs.News.dll through os-web, so call it on the type.
            NewsModule.AddNews(tayOs);
#pragma warning restore CS0436
            // News's public fetcher uses this named client; scripted responses replace its network handler.
            services.AddHttpClient("news-public").ConfigurePrimaryHttpMessageHandler(() => Http);
            configure?.Invoke(tayOs);
        });
    }

    public InMemoryNewsPublisherEntries Publishers { get; } = new();

    /// <summary>Every message logged through the host's loggers.</summary>
    public RecordingLoggerProvider Logs { get; } = new();

    public TayOsTestHost Host { get; }

    public ScriptedHttpHandler Http { get; }

    public static HttpResponseMessage Rss(string document = RssFixture) => new(HttpStatusCode.OK) { Content = new StringContent(document) };

    /// <summary>Opens a new owner with in-memory stores, after <paramref name="seed"/> adds what it already follows.</summary>
    public async Task<(TayOsTestHost.OpenedUser User, Owner Stores)> OpenAsync(Action<Owner>? seed = null)
    {
        var id = Guid.NewGuid();
        var feeds = new InMemoryNewsFeedStore(id, Host.Changes);
        var credentials = new InMemoryNewsFetchCredentials();
        var stores = new Owner(feeds, new InMemoryNewsOpmlListStore(id, Host.Changes, feeds), credentials,
            new InMemoryNewsRefreshStore(id, Host.Changes, feeds, credentials, Clock));
        _owners[id] = stores;
        seed?.Invoke(stores);
        var data = new OwnerData(id, Host.Services.GetServices<IDbModelBuilderPlugin>());
        return (await Host.OpenUserAsync(id, features => features.Set<IUserData>(data)), stores);
    }

    /// <summary>Runs one attempt of News's refresh job for <paramref name="feeds"/> as <paramref name="user"/>.</summary>
    public Task<JobOutcome> RefreshAsync(TayOsTestHost.OpenedUser user, params Guid[] feeds) =>
        RefreshAsync(new Attempt(user), feeds);

    /// <summary>Runs <paramref name="attempt"/> of News's refresh job for <paramref name="feeds"/>.</summary>
    public Task<JobOutcome> RefreshAsync(Attempt attempt, Guid[] feeds, Guid[]? lists = null, CancellationToken ct = default)
    {
        var job = attempt.User.Services.GetServices<JobRegistration>().Single(registration => registration.Kind == NewsJobKinds.RefreshNews);
        return job.RunAsync(attempt.User.Services, JsonSerializer.Serialize(new NewsRefreshPayload(feeds, lists ?? [])), attempt, ct);
    }

    public ValueTask DisposeAsync()
    {
        Http.Dispose();
        return Host.DisposeAsync();
    }

    private static IUserProviders AllProvidersEnabled()
    {
        var providers = Substitute.For<IUserProviders>();
        providers.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        return providers;
    }

    public sealed record Owner(InMemoryNewsFeedStore Feeds, InMemoryNewsOpmlListStore Lists, InMemoryNewsFetchCredentials Credentials,
        InMemoryNewsRefreshStore Refresh);

    /// <summary>
    /// Starts at the wall clock and moves only when advanced, but steps the timestamp an hour on each read, so the
    /// fetcher's per-origin request spacing never waits.
    /// </summary>
    public sealed class SteppingTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _start = System.GetUtcNow();
        private long _timestamp;
        private long _advancedTicks;

        public override DateTimeOffset GetUtcNow() => _start.AddTicks(Interlocked.Read(ref _advancedTicks));

        public override long GetTimestamp() => Interlocked.Add(ref _timestamp, TimestampFrequency * 3600);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _advancedTicks, by.Ticks);
    }

    /// <summary>A database failure a retry can fix, as the platform's detector classifies it.</summary>
    internal sealed class SyntheticDatabaseOutage() : Exception("Synthetic database outage.");

    private sealed class TransientFailures : ITransientFailureDetector
    {
        public bool IsTransient(Exception? exception) => exception is SyntheticDatabaseOutage;
    }

    /// <summary>One attempt of a refresh job that records its checkpoints.</summary>
    internal sealed class Attempt(TayOsTestHost.OpenedUser user, Guid? jobId = null, Guid? executionId = null)
        : JobContext(Info(user.Id, jobId ?? Guid.NewGuid(), executionId ?? Guid.NewGuid()), user, JobConnection.None, 0, 0, null)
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

        private static JobInfo Info(Guid owner, Guid jobId, Guid executionId) =>
            new(jobId, executionId, NewsJobKinds.RefreshNews, 1, null, new(owner, jobId, Guid.NewGuid()));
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
            .UseModelPlugins(plugins)
            .Options;

        public Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken ct) =>
            Task.FromResult<TayOsDbContextBase>(new OwnerContext(_options, owner));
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
