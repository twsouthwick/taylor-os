using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Data;

/// <summary>
/// Opens each user in its own service scope. Disposing the user releases its feature hosts, then the scope.
/// </summary>
internal sealed class ScopedTayOsUsers(IServiceScopeFactory scopes) : TayOsUsers
{
    public override async ValueTask<IOpenTayOsUser> OpenAsync(TayOsUser owner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var scope = scopes.CreateAsyncScope();
        TayOsUserHost? host = null;
        try
        {
            host = scope.ServiceProvider.GetService<TayOsUserHost>();
            if (host is null)
                throw new InvalidOperationException("Opening a Taylor OS user requires the user features to be registered.");
            return new OpenedUser(scope, await host.BuildAsync(owner.Id, ct));
        }
        catch
        {
            // A failed chain releases only the user's own host. Release any keyed hosts before the scoped services they use.
            if (host is not null)
                await scope.ServiceProvider.GetRequiredService<FeatureHostLifetime>().DisposeAsync();
            await scope.DisposeAsync();
            throw;
        }
    }

    internal sealed class OpenedUser(AsyncServiceScope scope, ITayOsUser user) : IOpenTayOsUser, IServiceScope
    {
        private int _disposed;

        public Guid Id => user.Id;
        public IFeatureCollection Features => user.Features;
        public IChangeToken ChangeToken => user.ChangeToken;
        public IServiceProvider ServiceProvider => scope.ServiceProvider;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            // Release the feature hosts before the scope disposes the services their resources may still use.
            await scope.ServiceProvider.GetRequiredService<FeatureHostLifetime>().DisposeAsync();
            await scope.DisposeAsync();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            ((IDisposable)scope.ServiceProvider.GetRequiredService<FeatureHostLifetime>()).Dispose();
            ((IDisposable)scope).Dispose();
        }
    }
}
