using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;

namespace TayOs.Services;

internal sealed class DatabaseRetention(IServiceScopeFactory scopes, TimeProvider time, ILogger<DatabaseRetention> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            try
            {
                await using var scope = await scopes.CreateSystemScopeAsync();
                await scope.ServiceProvider.GetRequiredService<DatabaseRetentionStore>().PruneAsync(stoppingToken);
            }
            catch (Exception exception) when (TransientDatabaseFailure.IsTransient(exception) && !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not prune expired dashboard data. Retention will retry on its next run.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

internal static class DatabaseRetentionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers the hourly retention sweep of expired owner data.</summary>
        public IServiceCollection AddDatabaseRetention()
        {
            services.TryAddSingleton<DatabaseRetentionStore>();
            services.AddHostedService<DatabaseRetention>();
            return services;
        }
    }
}
