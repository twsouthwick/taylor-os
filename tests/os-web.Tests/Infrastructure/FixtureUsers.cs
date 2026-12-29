using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Pages;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

/// <summary>
/// Hands a browser fixture's pages their user as the platform does: middleware sets it in <c>HttpContext.Features</c> for
/// prerendering, and the user boundary opens it for the circuit through <see cref="TayOsUsers"/>. A user without a change
/// feature watches the host's <see cref="IOwnerChanges"/>. <paramref name="circuitOpening"/> lets a test hold the circuit's open.
/// </summary>
internal static class FixtureUsers
{
    public static IServiceCollection AddFixtureUsers(this IServiceCollection services, Func<ITayOsUser> create,
        Func<Task>? circuitOpening = null) =>
        services.AddSingleton(new Factory(create))
            .AddSingleton<TayOsUsers>(provider => new Users(provider.GetRequiredService<Factory>(), provider, circuitOpening));

    public static IApplicationBuilder UseFixtureUser(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (OwnerIdentity.GetTayOsUser(context.User) is not null)
            context.Features.Set<ITayOsUser>(context.RequestServices.GetRequiredService<Factory>().Open(context.RequestServices));
        await next(context);
    });

    private sealed class Factory(Func<ITayOsUser> create)
    {
        public IOpenTayOsUser Open(IServiceProvider services)
        {
            var user = create();
            if (user.Features.Get<IUserChanges>() is null)
                user.Features.Set<IUserChanges>(new Changes(services.GetRequiredService<IOwnerChanges>()));
            if (user.Features.Get<IUserPageLayouts>() is null)
                user.Features.Set<IUserPageLayouts>(new TestUsers.DefaultPageLayouts());
            return new Opened(user);
        }
    }

    private sealed class Users(Factory factory, IServiceProvider services, Func<Task>? opening) : TayOsUsers
    {
        public override async ValueTask<IOpenTayOsUser> OpenAsync(TayOsUser owner, CancellationToken ct = default)
        {
            if (opening is not null)
                await opening().WaitAsync(ct);
            return factory.Open(services);
        }
    }

    private sealed class Opened(ITayOsUser user) : IOpenTayOsUser
    {
        public Guid Id => user.Id;
        public IFeatureCollection Features => user.Features;
        public IChangeToken ChangeToken => user.ChangeToken;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Changes(IOwnerChanges changes) : IUserChanges
    {
        public IChangeToken Watch(ChangeTopic topic) => changes.Watch(topic);
    }
}
