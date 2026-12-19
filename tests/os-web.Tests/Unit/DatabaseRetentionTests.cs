using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class DatabaseRetentionTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly ILogger<DatabaseRetention> _logger = Substitute.For<ILogger<DatabaseRetention>>();
    private readonly IDbContextFactory<TayOsDbContext> _contexts = Substitute.For<IDbContextFactory<TayOsDbContext>>();
    private readonly SemaphoreSlim _attempts = new(0);
    private readonly List<int> _warningsBeforeAttempt = [];

    [Fact]
    public async Task TransientFailuresAreLoggedAndRetriedOnTheNextHourlyRun()
    {
        FailWith(() => new NpgsqlException("Connection lost.", new IOException("Connection reset.")));
        using var services = Services();
        using var retention = new DatabaseRetention(services.GetRequiredService<IServiceScopeFactory>(), _time, _logger);

        await retention.StartAsync(default);
        Assert.True(await _attempts.WaitAsync(Wait));
        _time.Advance(TimeSpan.FromMinutes(59));
        Assert.False(await _attempts.WaitAsync(TimeSpan.FromMilliseconds(100)));
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await _attempts.WaitAsync(Wait));
        _time.Advance(TimeSpan.FromHours(1));
        Assert.True(await _attempts.WaitAsync(Wait));
        await retention.StopAsync(default);

        // Each run starts only after the previous failure was logged.
        Assert.Equal([0, 1, 2], _warningsBeforeAttempt);
        Assert.False(retention.ExecuteTask!.IsFaulted);
    }

    [Fact]
    public async Task NonTransientFailuresStopRetention()
    {
        FailWith(() => new InvalidOperationException("Synthetic schema failure."));
        using var services = Services();
        using var retention = new DatabaseRetention(services.GetRequiredService<IServiceScopeFactory>(), _time, _logger);

        await retention.StartAsync(default);

        await Assert.ThrowsAsync<InvalidOperationException>(() => retention.ExecuteTask!.WaitAsync(Wait));
        Assert.Equal(0, Warnings());
    }

    private ServiceProvider Services()
    {
        var services = new ServiceCollection().AddScoped(sp =>
        {
            sp.GetRequiredService<CurrentUserScope>().RequireSystem();
            return new DatabaseRetentionStore(_contexts, _time);
        });
        services.AddTaylorOsExecutionScopes();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private void FailWith(Func<Exception> failure) =>
        _contexts.CreateDbContextAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            _warningsBeforeAttempt.Add(Warnings());
            _attempts.Release();
            return Task.FromException<TayOsDbContext>(failure());
        });

    private int Warnings() => _logger.ReceivedCalls().Count(call =>
        call.GetMethodInfo().Name == nameof(ILogger.Log) && call.GetArguments()[0] is LogLevel.Warning);
}
