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
