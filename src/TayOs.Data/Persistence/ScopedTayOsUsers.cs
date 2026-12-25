using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Data;

/// <summary>
/// Opens each user in its own service scope, bound to the owner so the user's links and the scoped services they resolve
/// see the same owner. Disposing the user releases its feature hosts, then the scope.
/// </summary>
internal sealed class ScopedTayOsUsers(IServiceScopeFactory scopes) : TayOsUsers
{
    public override async ValueTask<IOpenTayOsUser> OpenAsync(TayOsUser owner, CancellationToken ct = default) =>
        await OpenScopeAsync(scopes, owner, requireUser: true, ct);

    /// <summary>
    /// Opens <paramref name="owner"/>'s scope and builds its user. Without <paramref name="requireUser"/>, a host that
    /// doesn't register user features gets a bound scope with no built user, as user scopes always have.
    /// </summary>
    internal static async ValueTask<OpenedUser> OpenScopeAsync(IServiceScopeFactory scopes, TayOsUser owner, bool requireUser,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var scope = scopes.CreateAsyncScope();
        TayOsUserHost? host = null;
        try
        {
            scope.ServiceProvider.GetRequiredService<CurrentUserScope>().Bind(owner);
            host = scope.ServiceProvider.GetService<TayOsUserHost>();
            if (host is null && requireUser)
                throw new InvalidOperationException("Opening a Taylor OS user requires the user features to be registered.");
            if (host is not null)
                await host.BuildAsync(ct);
            return new OpenedUser(scope, host?.User);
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

    internal sealed class OpenedUser(AsyncServiceScope scope, ITayOsUser? user) : IOpenTayOsUser, IServiceScope
    {
        private int _disposed;

        private ITayOsUser User => user ?? throw new InvalidOperationException("This scope has no built Taylor OS user.");

        public Guid Id => User.Id;
        public IFeatureCollection Features => User.Features;
        public IChangeToken ChangeToken => User.ChangeToken;
        public IServiceProvider ServiceProvider => scope.ServiceProvider;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            // Release the feature hosts before the scope disposes the services their resources may still use.
            if (user is not null)
                await scope.ServiceProvider.GetRequiredService<FeatureHostLifetime>().DisposeAsync();
            await scope.DisposeAsync();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (user is not null)
                ((IDisposable)scope.ServiceProvider.GetRequiredService<FeatureHostLifetime>()).Dispose();
            ((IDisposable)scope).Dispose();
        }
    }
}
