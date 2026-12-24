using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

/// <summary>
/// Builds a scope's <see cref="ITayOsUser"/> once, through the <see cref="IUserFeatureContext"/> chain, after the scope's
/// owner is bound. User scopes, requests and circuits await <see cref="BuildAsync"/>; resolving the user before then throws.
/// </summary>
internal sealed class TayOsUserHost(IServiceProvider services, ICurrentUser current, IOwnerChanges changes)
{
    private readonly Lock _gate = new();
    private Task? _build;
    private ITayOsUser? _user;

    public ITayOsUser User => Volatile.Read(ref _user) ?? throw new InvalidOperationException(
        "The Taylor OS user hasn't been built for this scope. Open user scopes with CreateUserScopeAsync, or bind the "
        + "owner through the request or circuit, before resolving ITayOsUser.");

    /// <summary>Runs the user feature chain for the bound owner. Later calls return the first build.</summary>
    public Task BuildAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return _build ??= BuildCoreAsync(ct);
        }
    }

    private async Task BuildCoreAsync(CancellationToken ct)
    {
        var id = current.User.Id;
        // Watch before the links read, so a change that commits while the user is built still fires the token.
        var changed = new CompositeChangeToken([changes.Watch(ChangeTopic.Account()), changes.Watch(ChangeTopic.FeedSources)]);
        var user = new BuiltUser(id, new FeatureCollection(), changed);
        if (services.GetService<IFeatureChain<IUserFeatureContext>>() is { } chain)
        {
            await chain.AddFeaturesAsync(new Context(user, services), ct);
        }
        Volatile.Write(ref _user, user);
    }

    private sealed record BuiltUser(Guid Id, IFeatureCollection Features, IChangeToken ChangeToken) : ITayOsUser;

    private sealed record Context(ITayOsUser Host, IServiceProvider Services) : IUserFeatureContext;
}

internal static class TayOsUserHostExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Exposes each scope's built <see cref="ITayOsUser"/>, which user scopes, requests and circuits build when they bind their owner.</summary>
        public IServiceCollection AddTayOsUserHost()
        {
            services.TryAddScoped<TayOsUserHost>();
            services.TryAddScoped<ITayOsUser>(provider => provider.GetRequiredService<TayOsUserHost>().User);
            return services;
        }
    }
}
