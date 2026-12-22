using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

/// <summary>The durable job queue and worker services over a test database, for tests that queue and run jobs.</summary>
internal static class QueueTestServices
{
    internal static void AddQueueServices(IServiceCollection services, IDbContextFactory<TayOsDbContext> factory)
    {
        var host = Host.CreateEmptyApplicationBuilder(null);
        foreach (var descriptor in services.ToArray())
        {
            host.Services.Add(descriptor);
        }

        host.TayOs.AddSystemDbContextFactory().AddJobs();
        services.Clear();
        foreach (var descriptor in host.Services)
        {
            services.Add(descriptor);
        }

        services.AddLogging();
        services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        services.AddHybridCache();
        services.AddSingleton<ISharedCache, SharedCache>();
        services.AddSingleton(factory);
        services.AddSingleton<OwnerContexts>();
        services.AddScoped<IUserDbContextFactory, UserDbContextFactory>();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(new ProtectedCache(new EphemeralDataProtectionProvider()));
        services.TryAddSingleton(TimeProvider.System);
        services.AddOwnerChanges();
        services.AddTaylorOsExecutionScopes();
        services.AddJobTestUser();
        services.AddOptions<JobRunnerOptions>();
    }

    internal static Task<Guid> CreateOwnerAsync(IDbContextFactory<TayOsDbContext> factory, string name) =>
        new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", name, null, default);
}
