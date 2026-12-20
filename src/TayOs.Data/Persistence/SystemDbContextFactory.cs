using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

internal sealed class SystemDbContextFactory(CurrentUserScope scope, IDbContextFactory<TayOsDbContext> factory)
    : ISystemDbContextFactory
{
    public async Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken ct)
    {
        scope.RequireSystem();
        return await factory.CreateDbContextAsync(ct);
    }
}

internal static class SystemDbContextFactoryRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddSystemDbContextFactory()
        {
            builder.Builder.Services.TryAddScoped<ISystemDbContextFactory, SystemDbContextFactory>();
            return builder;
        }
    }
}
