using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;

namespace TayOs.Services;

internal sealed class DatabaseRetention(IServiceScopeFactory scopes, TimeProvider time, ILogger<DatabaseRetention> logger,
    ITransientFailureDetector transientFailures)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            await PruneAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Prunes the platform's expired data, then runs each module's <see cref="IRetentionPolicy"/>.</summary>
    internal async Task PruneAsync(CancellationToken stoppingToken)
    {
        await using var scope = await scopes.CreateSystemScopeAsync();
        await RunAsync(() => scope.ServiceProvider.GetRequiredService<DatabaseRetentionStore>().PruneAsync(stoppingToken),
            exception => logger.LogWarning(exception, "Could not prune expired dashboard data. Retention will retry on its next run."));
        foreach (var policy in scope.ServiceProvider.GetServices<IRetentionPolicy>())
        {
            // One policy's transient failure doesn't stop the others.
            await RunAsync(() => policy.PruneAsync(time.GetUtcNow(), stoppingToken), exception => logger.LogWarning(exception,
                "Could not run retention policy {RetentionPolicy}. It will retry on its next run.", policy.GetType().Name));
        }

        async Task RunAsync(Func<Task> prune, Action<Exception> logFailure)
        {
            try
            {
                await prune();
            }
            catch (Exception exception) when (transientFailures.IsTransient(exception) && !stoppingToken.IsCancellationRequested)
            {
                logFailure(exception);
            }
        }
    }
}

internal static class DatabaseRetentionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers the hourly retention sweep of expired owner data.</summary>
        public IServiceCollection AddDatabaseRetention()
        {
            services.TryAddScoped<DatabaseRetentionStore>();
            services.AddHostedService<DatabaseRetention>();
            return services;
        }
    }
}
