using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace TayOs.Tests.Infrastructure;

// Keep AppHost integration tests from building the same web project concurrently.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AppHostCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "AppHost integration";
}

public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly Lazy<Task<(DistributedApplication App, string ConnectionString)>> _postgres = new(StartAsync);

    internal async Task<PostgresTestDatabase> CreateEmptyAsync() =>
        await PostgresTestDatabase.CreateEmptyAsync((await _postgres.Value).ConnectionString);

    internal async Task<PostgresTestDatabase> CreateAppMigratedAsync() =>
        await PostgresTestDatabase.CreateAppMigratedAsync((await _postgres.Value).ConnectionString);

    // The collection also contains database-free tests; only creating a database starts the AppHost.
    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_postgres.IsValueCreated && _postgres.Value.IsCompletedSuccessfully)
        {
            await (await _postgres.Value).App.DisposeAsync();
        }
    }

    private static async Task<(DistributedApplication, string)> StartAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        var app = await BuildAppAsync(ct);
        try
        {
            await app.StartAsync(ct);
            await app.ResourceNotifications.WaitForResourceHealthyAsync("postgres", WaitBehavior.StopOnResourceUnavailable, ct);
            var connectionString = await app.GetConnectionStringAsync("postgres", ct)
                ?? throw new InvalidOperationException("The AppHost postgres resource did not expose a connection string.");
            return (app, connectionString);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    internal static async Task<DistributedApplication> BuildAppAsync(CancellationToken ct)
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.TayOs_AppHost>(ct);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Parameters:postgres-password"] = Guid.NewGuid().ToString("N")
        });

        foreach (var resource in builder.Resources.Where(resource =>
                     resource.Name != "postgres" && resource is not ParameterResource).ToArray())
        {
            builder.Resources.Remove(resource);
        }

        return await builder.BuildAsync(ct);
    }
}
