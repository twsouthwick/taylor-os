using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TayOs.Data;

internal static class PostgresHealthCheck
{
    internal static void AddPostgresHealthCheck(this IServiceCollection services, IConfiguration configuration) =>
        services.AddDatabaseHealthCheck("postgres", options =>
        {
            var settings = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("taylordb"))
            {
                Timeout = 2,
                Pooling = false
            };
            options.UseNpgsql(settings.ConnectionString);
        });
}
