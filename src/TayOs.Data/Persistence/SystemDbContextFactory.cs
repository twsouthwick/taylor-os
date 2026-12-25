using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

/// <summary>Opens unbound contexts for owner-agnostic system services, which take any owner ID they act on explicitly.</summary>
internal sealed class SystemDbContextFactory(IDbContextFactory<TayOsDbContext> factory) : ISystemDbContextFactory
{
    public async Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken ct) => await factory.CreateDbContextAsync(ct);
}

internal static class SystemDbContextFactoryRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddSystemDbContextFactory()
        {
            builder.Builder.Services.TryAddSingleton<ISystemDbContextFactory, SystemDbContextFactory>();
            return builder;
        }
    }
}
