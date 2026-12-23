using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace TayOs.Services;

internal sealed class TaylorOsDatabaseHealthCheck(IConfiguration configuration) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        // Use a fresh connection so the probe cannot succeed on a stale pooled connection.
        // Npgsql's connection timeout also bounds a stalled startup handshake.
        var settings = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("taylordb"))
        {
            Timeout = 2,
            Pooling = false
        };
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (NpgsqlException)
        {
            return HealthCheckResult.Unhealthy();
        }
    }
}

internal static class TaylorOsDatabaseHealthCheckExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Adds the PostgreSQL readiness check.</summary>
        public IServiceCollection AddDatabaseHealthCheck()
        {
            services.AddHealthChecks();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<HealthCheckServiceOptions>, Registration>());
            return services;
        }
    }

    private sealed class Registration : IConfigureOptions<HealthCheckServiceOptions>
    {
        public void Configure(HealthCheckServiceOptions options) => options.Registrations.Add(new HealthCheckRegistration(
            "postgres", ActivatorUtilities.GetServiceOrCreateInstance<TaylorOsDatabaseHealthCheck>, failureStatus: null, tags: null,
            timeout: TimeSpan.FromSeconds(3)));
    }
}
