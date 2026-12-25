using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using TayOs.Ai;
using TayOs.Data;
using TayOs.Provider.Google;
using TayOs.Jobs;
using TayOs.Plugins;
using TayOs.Provider.Microsoft;
using TayOs.Services;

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

    internal static async Task<PostgresTestDatabase> CreateEmptyAsync(string connectionString)
    {
        var adminBuilder = new NpgsqlConnectionStringBuilder(connectionString)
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

        var testBuilder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = databaseName,
            Pooling = false
        };
        return new PostgresTestDatabase(databaseName, adminBuilder.ConnectionString, testBuilder.ConnectionString);
    }

    internal static async Task<PostgresTestDatabase> CreateAppMigratedAsync(string connectionString, bool includeAccounts)
    {
        var database = await CreateEmptyAsync(connectionString);
        try
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddLogging().AddSingleton(database.CreateContextFactory());
            builder.TayOs.AddJobs().AddDbModelPlugin<CopilotSessionModel>();
            if (includeAccounts)
            {
                builder.TayOs.AddGoogle().AddMicrosoft();
            }
            builder.Services.RemoveAll<IHostedService>();
            builder.Services.AddPostgresDatabaseMigrator();
            await using var services = builder.Services.BuildServiceProvider();
            await services.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single().StartingAsync(default);
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    internal static async Task ApplyMigrationsAsync(IDbContextFactory<TayOsDbContext> factory, IServiceCollection? registrations = null)
    {
        registrations ??= new ServiceCollection();
        registrations.AddLogging().AddSingleton(factory).AddPostgresDatabaseMigrator();
        await using var services = registrations.BuildServiceProvider();
        await ActivatorUtilities.CreateInstance<DatabaseMigrator>(services).StartingAsync(default);
    }

    public IDbContextFactory<TayOsDbContext> CreateContextFactory(params IInterceptor[] interceptors) =>
        CreateContextFactory([], interceptors);

    internal IDbContextFactory<TayOsDbContext> CreateAccountContextFactory()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.TayOs.AddGoogle().AddMicrosoft();
        using var services = builder.Services.BuildServiceProvider();
        return CreateContextFactory(services.GetServices<IDbModelBuilderPlugin>());
    }

    /// <summary>
    /// Creates <paramref name="owner"/>'s store for <paramref name="provider"/> the way the platform's user link does, for a
    /// user whose data opens <paramref name="contexts"/>.
    /// </summary>
    internal static async Task<IProviderAccountStore> CreateAccountStoreAsync(string provider, Guid owner, IUserDbContextFactory contexts,
        IDataProtectionProvider protection, TimeProvider clock, IOwnerChangePublisher changes, IJobLifecycleStore jobs,
        params IAccountRemovalObserver[] observers)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.TayOs.AddGoogle().AddMicrosoft();
        builder.Services.AddLogging().AddSingleton(protection).AddSingleton(clock).AddSingleton(changes).AddSingleton(jobs);
        foreach (var observer in observers)
        {
            builder.Services.AddSingleton(observer);
        }
        var services = builder.Services.BuildServiceProvider();
        var user = new AccountStoreUser(owner, new FeatureCollection());
        user.Features.Set<IUserData>(new UserData(contexts));
        await services.GetRequiredService<IFeatureChain<IUserFeatureContext>>()
            .AddFeaturesAsync(new AccountStoreUserContext(user, services), default);
        return user.AccountStore(provider);
    }

    private sealed record AccountStoreUser(Guid Id, IFeatureCollection Features) : ITayOsUser
    {
        public Microsoft.Extensions.Primitives.IChangeToken ChangeToken =>
            Microsoft.Extensions.FileProviders.NullChangeToken.Singleton;
    }

    private sealed record AccountStoreUserContext(ITayOsUser Host, IServiceProvider Services) : IUserFeatureContext
    {
        public void Watch(TayOs.Models.ChangeTopic topic)
        {
        }
    }

    private sealed class UserData(IUserDbContextFactory contexts) : IUserData
    {
        public Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            contexts.CreateDbContextAsync(cancellationToken);
    }

    public IDbContextFactory<TayOsDbContext> CreateContextFactory(IEnumerable<IDbModelBuilderPlugin> plugins, params IInterceptor[] interceptors)
    {
        var modelPlugins = plugins.Prepend(new CopilotSessionModel()).Prepend(new JobsModel()).DistinctBy(plugin => plugin.Name);
        var builder = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseTaylorOsPostgres(ConnectionString)
            // Different test plugin sets intentionally use separate EF service providers in the same process.
            .ConfigureWarnings(warnings => warnings.Log(CoreEventId.ManyServiceProvidersCreatedWarning))
            .UseModelPlugins(modelPlugins);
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
        public TayOsDbContext CreateDbContext() => new(options, PostgresPlatformOperations.Instance);

        public Task<TayOsDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CreateDbContext());
        }
    }
}
