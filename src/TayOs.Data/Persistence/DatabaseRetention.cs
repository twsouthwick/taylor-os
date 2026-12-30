using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;

namespace TayOs.Services;

/// <summary>
/// Runs every <see cref="IRetentionPolicy"/>, including the platform's job history, once an hour. The hosted loop owns
/// the timer; <see cref="RunOnceAsync"/> runs one sweep.
/// </summary>
internal sealed class DatabaseRetention(IServiceScopeFactory scopes, TimeProvider time, ILogger<DatabaseRetention> logger,
    ITransientFailureDetector transientFailures)
    : BackgroundService, IScheduledWork
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            await RunOnceAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Runs each retention policy in a system scope. One policy's transient failure doesn't stop the others.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        await using var scope = await scopes.CreateSystemScopeAsync();
        foreach (var policy in scope.ServiceProvider.GetServices<IRetentionPolicy>())
        {
            try
            {
                await policy.PruneAsync(time.GetUtcNow(), ct);
            }
            catch (Exception exception) when (transientFailures.IsTransient(exception) && !ct.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not run retention policy {RetentionPolicy}. It will retry on its next run.",
                    policy.GetType().Name);
            }
        }
    }
}

internal static class DatabaseRetentionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers the hourly retention sweep and the platform's job-history policy.</summary>
        public IServiceCollection AddDatabaseRetention()
        {
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRetentionPolicy, JobHistoryRetention>());
            if (services.Any(descriptor => descriptor.ServiceType == typeof(DatabaseRetention)))
                return services;
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton<DatabaseRetention>();
            services.AddHostedService(sp => sp.GetRequiredService<DatabaseRetention>());
            services.AddSingleton<IScheduledWork>(sp => sp.GetRequiredService<DatabaseRetention>());
            return services;
        }
    }
}
