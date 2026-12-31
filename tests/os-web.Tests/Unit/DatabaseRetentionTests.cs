using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class DatabaseRetentionTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _time = new(Now);

    [Fact]
    public async Task ASweepRunsEveryPolicyAsTheSystemEvenAfterAnotherPolicysTransientFailure()
    {
        // Arrange
        var failing = new RecordingPolicy(() => new NpgsqlException("Synthetic timeout.", new TimeoutException()));
        var pruned = new RecordingPolicy();
        await using var services = Services(failing, pruned);

        // Act
        await services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Equal([Now], failing.Runs);
        Assert.Equal([Now], pruned.Runs);
        Assert.True(failing.ResolvedAsSystem && pruned.ResolvedAsSystem);
    }

    [Fact]
    public async Task ASweepStopsOnANonTransientFailure()
    {
        // Arrange
        var failing = new RecordingPolicy(() => new InvalidOperationException("Synthetic schema failure."));
        await using var services = Services(failing);
        var retention = services.GetRequiredService<IScheduledWork>();

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => retention.RunOnceAsync(default));
    }

    [Fact]
    public async Task TheHostedLoopSweepsOnStart()
    {
        // Arrange
        var policy = new RecordingPolicy(() => new NpgsqlException("Synthetic outage.", new IOException("Connection reset.")));
        await using var services = Services(policy);
        var loop = services.GetServices<IHostedService>().Single();

        // Act
        await loop.StartAsync(default);
        var started = await policy.Started.WaitAsync(Wait);
        await loop.StopAsync(default);

        // Assert
        Assert.True(started);
        Assert.Equal([Now], policy.Runs);
    }

    [Theory]
    [InlineData(59, false)]
    [InlineData(60, true)]
    public async Task TheHostedLoopSweepsAgainOnlyAfterAnHourEvenAfterATransientFailure(int minutes, bool sweeps)
    {
        // Arrange
        var policy = new RecordingPolicy(() => new NpgsqlException("Synthetic outage.", new IOException("Connection reset.")));
        await using var services = Services(policy);
        var loop = services.GetServices<IHostedService>().Single();
        await loop.StartAsync(default);
        if (!await policy.Started.WaitAsync(Wait))
            throw new TimeoutException("The first sweep did not start.");

        // Act
        _time.Advance(TimeSpan.FromMinutes(minutes));
        var swept = await policy.Started.WaitAsync(sweeps ? Wait : TimeSpan.FromMilliseconds(100));
        await loop.StopAsync(default);

        // Assert
        DateTimeOffset[] expected = sweeps ? [Now, Now.AddMinutes(minutes)] : [Now];
        Assert.Equal(sweeps, swept);
        Assert.Equal(expected, policy.Runs);
    }

    private ServiceProvider Services(params RecordingPolicy[] policies)
    {
        var contexts = Substitute.For<IDbContextFactory<TayOsDbContext>>();
        contexts.CreateDbContextAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<TayOsDbContext>(new NpgsqlException("Connection lost.", new IOException("Connection reset."))));
        var services = new ServiceCollection().AddLogging()
            .AddSingleton<TimeProvider>(_time)
            .AddSingleton(contexts)
            .AddSingleton(Substitute.For<IJobLifecycleStore>())
            .AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        foreach (var policy in policies)
            services.AddScoped<IRetentionPolicy>(sp => policy.ResolvedIn(sp));
        services.AddDatabaseRetention();
        services.AddTaylorOsExecutionScopes();
        return services.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>Records each run's time and whether it was resolved without a user, then fails if asked.</summary>
    private sealed class RecordingPolicy(Func<Exception>? failure = null) : IRetentionPolicy
    {
        private readonly List<DateTimeOffset> _runs = [];

        public bool ResolvedAsSystem { get; private set; }

        public IReadOnlyList<DateTimeOffset> Runs
        {
            get
            {
                lock (_runs)
                    return [.. _runs];
            }
        }

        public SemaphoreSlim Started { get; } = new(0);

        public RecordingPolicy ResolvedIn(IServiceProvider services)
        {
            ResolvedAsSystem = services.GetService<ITayOsUser>() is null;
            return this;
        }

        public Task PruneAsync(DateTimeOffset now, CancellationToken ct)
        {
            lock (_runs)
                _runs.Add(now);
            Started.Release();
            return failure is null ? Task.CompletedTask : Task.FromException(failure());
        }
    }
}
