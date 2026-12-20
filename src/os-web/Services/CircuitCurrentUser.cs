using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class CircuitCurrentUser(AuthenticationStateProvider authentication, CurrentUserScope scope)
    : CircuitHandler, IDisposable
{
    private readonly Lock _gate = new();
    private Task<TayOsUser>? _current;

    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            authentication.AuthenticationStateChanged += AuthenticationChanged;
            Volatile.Write(ref _current, RequireOwnerAsync(authentication.GetAuthenticationStateAsync()));
            scope.Bind(GetUser);
            return GetLatest();
        }
    }

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken) =>
        GetLatest().WaitAsync(cancellationToken);

    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(
        Func<CircuitInboundActivityContext, Task> next) => async activity =>
    {
        // Blazor also dispatches circuit initialization through this pipeline.
        if (Volatile.Read(ref _current) is { } current)
        {
            await current;
            GetUser();
        }

        await next(activity);
    };

    private void AuthenticationChanged(Task<AuthenticationState> changed)
    {
        lock (_gate)
        {
            // Validate every transition against the first owner, even if no component read it.
            Volatile.Write(ref _current, RequireSameOwnerAsync(GetLatest(), changed));
        }
    }

    private TayOsUser GetUser()
    {
        var current = GetLatest();
        return current.IsCompleted
            ? current.GetAwaiter().GetResult()
            : throw new UnauthorizedAccessException("The Taylor OS circuit owner is being verified.");
    }

    private Task<TayOsUser> GetLatest() => Volatile.Read(ref _current)
        ?? throw new UnauthorizedAccessException("The Taylor OS circuit has no owner.");

    private static async Task<TayOsUser> RequireOwnerAsync(Task<AuthenticationState> state) =>
        OwnerIdentity.GetTayOsUser((await state).User)
        ?? throw new UnauthorizedAccessException("A signed-in Taylor OS owner is required.");

    private static async Task<TayOsUser> RequireSameOwnerAsync(Task<TayOsUser> prior, Task<AuthenticationState> state)
    {
        var owner = await prior;
        var updated = await RequireOwnerAsync(state);
        return updated.Id == owner.Id
            ? owner
            : throw new UnauthorizedAccessException("The Taylor OS circuit owner has changed.");
    }

    public void Dispose() => authentication.AuthenticationStateChanged -= AuthenticationChanged;
}

internal static class CircuitCurrentUserExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Binds the signed-in owner to each Blazor circuit and cascades the current user to components.</summary>
        public IServiceCollection AddCircuitCurrentUser()
        {
            if (services.Any(d => d.ServiceType == typeof(CircuitHandler) && d.ImplementationType == typeof(CircuitCurrentUser)))
            {
                return services;
            }

            services.AddCascadingAuthenticationState();
            services.AddCascadingValue(provider => provider.GetRequiredService<ICurrentUser>());
            services.AddScoped<CircuitHandler, CircuitCurrentUser>();
            return services;
        }
    }
}
