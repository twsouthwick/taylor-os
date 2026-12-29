using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Mountains;

public static class MountainsModule
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds saved ski resorts in the <c>mountains</c> schema. Each opened user gets them as <c>user.SavedSkiResorts</c>, and
        /// as <c>user.SkiResorts</c>, where each resort is an <see cref="ISkiResort"/> host whose mountain conditions come from
        /// provider links registered with <c>AddFeatureProvider&lt;ISkiResortFeatureContext, T&gt;</c>.
        /// </summary>
        public ITayOsBuilder AddMountains() =>
            builder.AddMountainsModel()
                .AddFeatureProvider<IUserFeatureContext, SkiResortUserLink>()
                .AddTodaySourceRequirement<SkiTodaySource>();
    }
}

internal sealed class SkiTodaySource : ITodaySourceRequirement
{
    public bool SuppliesNewspaper => false;

    public async Task<bool> HasSourceAsync(ITayOsUser user, CancellationToken ct) =>
        (await user.SavedSkiResorts.ListAsync(ct)).Count > 0;
}

/// <summary>
/// Mountains' owner link. Adds the user's resort store and the resort hosts, which load on first read rather than when the
/// user opens.
/// </summary>
internal sealed class SkiResortUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        context.Watch(ISkiResorts.Changed);
        context.Watch(IUserProviders.Changed);
        user.Features.Set<ISkiResorts>(ActivatorUtilities.CreateInstance<SkiResortStore>(context.Services, user));
        user.Features.Set<IUserSkiResorts>(new UserSkiResorts(user, context.Services));
        return next();
    }
}
