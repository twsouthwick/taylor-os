using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace TayOs.Data;

internal sealed class DatabaseHealthCheckContext(DbContextOptions<DatabaseHealthCheckContext> options) : DbContext(options);

internal static class DatabaseHealthCheck
{
    internal static void AddDatabaseHealthCheck(this IServiceCollection services, string name,
        Action<DbContextOptionsBuilder> configure)
    {
        // Only the readiness probe resolves a context directly; the application context remains factory-only.
        services.AddDbContext<DatabaseHealthCheckContext>(configure);
        services.AddHealthChecks().AddDbContextCheck<DatabaseHealthCheckContext>(name);
        services.PostConfigure<HealthCheckServiceOptions>(options =>
            options.Registrations.Single(check => check.Name == name).Timeout = TimeSpan.FromSeconds(3));
    }
}
