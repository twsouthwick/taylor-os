using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TayOs.Data;
using Xunit;

namespace TayOs.Data.Tests;

[Trait("Category", "Unit")]
public sealed class DatabaseMigratorTests
{
    [Fact]
    public async Task AppliesThePlatformThenContributionsInDependencyOrderUnderTheLock()
    {
        // Arrange
        var log = new ConcurrentQueue<string>();
        await using var services = Build(log, new Platform(log),
            new Contribution("c", ["b"], log), new Contribution("a", [], log), new Contribution("b", ["a"], log));

        // Act
        await Migrator(services).StartingAsync(default);

        // Assert
        Assert.Equal(["lock", "platform", "a", "b", "c", "unlock"], log);
    }

    [Fact]
    public async Task MigratesOnlyThePlatformWithoutContributions()
    {
        // Arrange
        var log = new ConcurrentQueue<string>();
        await using var services = Build(log, new Platform(log));

        // Act
        await Migrator(services).StartingAsync(default);

        // Assert
        Assert.Equal(["lock", "platform", "unlock"], log);
    }

    [Theory]
    [InlineData("b", "Database migrations depend on each other in a cycle: a -> b -> a.")]
    [InlineData("missing", "Database migration 'a' depends on 'missing', which isn't registered.")]
    public async Task CycleOrMissingDependencyFailsBeforeAnythingMigrates(string dependency, string message)
    {
        // Arrange
        var log = new ConcurrentQueue<string>();
        await using var services = Build(log, new Platform(log),
            new Contribution("a", [dependency], log), new Contribution("b", ["a"], log));

        // Act
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Migrator(services).StartingAsync(default));

        // Assert
        Assert.Equal(message, error.Message);
        Assert.Empty(log);
    }

    [Fact]
    public void RegisteringTwiceKeepsOneMigratorAheadOfOtherHostedServices()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddHostedService<RecordingService>();
        services.AddDatabaseMigrator();

        // Act
        services.AddDatabaseMigrator();

        // Assert
        Assert.Equal([typeof(DatabaseMigrator), typeof(RecordingService)], services
            .Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationType ?? d.ImplementationFactory?.Method.ReturnType));
    }

    [Fact]
    public async Task HostedServicesStartOnlyAfterMigrationFinishes()
    {
        // Arrange
        var log = new ConcurrentQueue<string>();
        var platform = new Platform(log) { Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var host = BuildHost(log, platform);

        var starting = host.StartAsync();
        await platform.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var eventsBeforeRelease = log.ToArray();

        // Act
        platform.Release.SetResult();
        await starting.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.DoesNotContain("service started", eventsBeforeRelease);
        Assert.Equal(["lock", "platform", "unlock", "service started"], log);
        await host.StopAsync();
    }

    [Fact]
    public async Task FailedMigrationLogsAndStopsTheHostBeforeOtherServicesStart()
    {
        // Arrange
        var log = new ConcurrentQueue<string>();
        var logs = new RecordingLoggerProvider();
        using var host = BuildHost(log, new Platform(log) { Failure = new InvalidOperationException("synthetic failure") }, logs);

        // Act
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());

        // Assert
        Assert.Equal("synthetic failure", error.Message);
        Assert.Equal(["lock", "unlock"], log);
        Assert.Contains(logs.Entries, entry => entry.Level == LogLevel.Critical
            && entry.Category == typeof(DatabaseMigrator).FullName
            && entry.Exception?.Message == "synthetic failure");
    }

    private static ServiceProvider Build(ConcurrentQueue<string> log, Platform platform, params IDatabaseMigration[] contributions)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        Register(services, log, platform, contributions);
        return services.BuildServiceProvider();
    }

    private static IHost BuildHost(ConcurrentQueue<string> log, Platform platform, ILoggerProvider? logs = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }
        builder.Services.AddSingleton(log);
        builder.Services.AddHostedService<RecordingService>();
        Register(builder.Services, log, platform, []);
        return builder.Build();
    }

    private static void Register(IServiceCollection services, ConcurrentQueue<string> log, Platform platform, IDatabaseMigration[] contributions)
    {
        services.AddSingleton<IDatabaseMigrationLock>(new Lock(log));
        services.AddSingleton<IPlatformDatabaseMigration>(platform);
        foreach (var contribution in contributions)
        {
            services.AddSingleton(contribution);
        }
        services.AddDatabaseMigrator();
    }

    private static DatabaseMigrator Migrator(IServiceProvider services) =>
        services.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single();

    private static DbContext EmptyContext() =>
        new(new DbContextOptionsBuilder().UseNpgsql("Host=127.0.0.1;Database=unused").Options);

    private sealed class Lock(ConcurrentQueue<string> log) : IDatabaseMigrationLock, IAsyncDisposable
    {
        public Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
        {
            log.Enqueue("lock");
            return Task.FromResult<IAsyncDisposable>(this);
        }

        public ValueTask DisposeAsync()
        {
            log.Enqueue("unlock");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Platform(ConcurrentQueue<string> log) : IPlatformDatabaseMigration
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource? Release { get; init; }

        public Exception? Failure { get; init; }

        public async ValueTask<DbContext> CreateContextAsync(CancellationToken cancellationToken)
        {
            Entered.SetResult();
            if (Failure is not null)
            {
                throw Failure;
            }
            if (Release is not null)
            {
                await Release.Task;
            }
            log.Enqueue("platform");
            return EmptyContext();
        }
    }

    private sealed class Contribution(string name, string[] dependsOn, ConcurrentQueue<string> log) : IDatabaseMigration
    {
        public string Name => name;

        public IReadOnlyCollection<string> DependsOn => dependsOn;

        public ValueTask<DbContext> CreateContextAsync(CancellationToken cancellationToken)
        {
            log.Enqueue(name);
            return ValueTask.FromResult(EmptyContext());
        }
    }

    private sealed class RecordingService(ConcurrentQueue<string> log) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            log.Enqueue("service started");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, LogLevel Level, Exception? Exception)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Entries);

        public void Dispose()
        {
        }

        private sealed class Logger(string category, ConcurrentQueue<(string, LogLevel, Exception?)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((category, logLevel, exception));
        }
    }
}
