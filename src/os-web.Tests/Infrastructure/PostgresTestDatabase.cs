using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TayOs.Data;

namespace TayOs.Tests.Infrastructure;

internal sealed class PostgresTestDatabase : IAsyncDisposable
{
    private readonly string _adminConnectionString;

    private PostgresTestDatabase(string databaseName, string adminConnectionString, string connectionString)
    {
        DatabaseName = databaseName;
        _adminConnectionString = adminConnectionString;
        ConnectionString = connectionString;
    }

    public string DatabaseName { get; }

    public string ConnectionString { get; }

    public static async Task<PostgresTestDatabase> CreateEmptyAsync()
    {
        var configuredConnectionString = Environment.GetEnvironmentVariable("TAYOS_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(configuredConnectionString))
        {
            throw new InvalidOperationException(
                "Set TAYOS_TEST_POSTGRES to a disposable local PostgreSQL connection before running persistence integration tests.");
        }

        var adminBuilder = new NpgsqlConnectionStringBuilder(configuredConnectionString)
        {
            Database = "postgres",
            Pooling = false
        };
        if (!IPAddress.TryParse(adminBuilder.Host, out var address) || !IPAddress.IsLoopback(address))
        {
            if (!string.Equals(adminBuilder.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Persistence integration tests only accept a loopback PostgreSQL host.");
            }
        }

        var databaseName = $"tayos_test_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection);
            await command.ExecuteNonQueryAsync();
        }

        var testBuilder = new NpgsqlConnectionStringBuilder(configuredConnectionString)
        {
            Database = databaseName,
            Pooling = false
        };
        return new PostgresTestDatabase(databaseName, adminBuilder.ConnectionString, testBuilder.ConnectionString);
    }

    public static async Task<PostgresTestDatabase> CreateAppMigratedAsync()
    {
        var database = await CreateEmptyAsync();
        try
        {
            await using var db = database.CreateContextFactory().CreateDbContext();
            await EnsureCreatedDatabaseUpgrader.MigrateAsync(db, NullLogger.Instance);
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public IDbContextFactory<TayOsDbContext> CreateContextFactory(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseNpgsql(ConnectionString, npgsql => npgsql.UseVector());
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }
        return new TestDbContextFactory(builder.Options);
    }

    public async ValueTask DisposeAsync()
    {
        await using var connection = new NpgsqlConnection(_adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{DatabaseName}\" WITH (FORCE)", connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class TestDbContextFactory(DbContextOptions<TayOsDbContext> options)
        : IDbContextFactory<TayOsDbContext>
    {
        public TayOsDbContext CreateDbContext() => new(options);

        public Task<TayOsDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CreateDbContext());
        }
    }
}
