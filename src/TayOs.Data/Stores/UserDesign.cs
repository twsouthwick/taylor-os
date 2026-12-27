using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

/// <summary>One owner's dashboard preferences. A missing row or column uses the default.</summary>
internal sealed class DashboardPreference : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string? DesignStyle { get; set; }
}

internal sealed class UserDesign(ITayOsUser user, DesignStyleCatalog catalog, IOwnerChangePublisher changes) : IUserDesign
{
    public IReadOnlyList<DesignStyle> Styles => catalog.Styles;

    public async Task<DesignStyle> GetAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreatePlatformDbContextAsync(ct);
        var saved = await db.DashboardPreferences.Select(preference => preference.DesignStyle).SingleOrDefaultAsync(ct);
        return catalog.Resolve(saved);
    }

    public async Task SetAsync(string styleId, CancellationToken ct)
    {
        var style = catalog.Find(styleId) ?? throw new UnknownDesignStyleException(styleId);

        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var preference = await db.DashboardPreferences.SingleOrDefaultAsync(ct);
        if (preference?.DesignStyle == style.Id)
            return;

        if (preference is null)
            db.DashboardPreferences.Add(new DashboardPreference { OwnerId = user.Id, DesignStyle = style.Id });
        else
            preference.DesignStyle = style.Id;

        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(user.Id, IUserDesign.Changed);
    }
}

/// <summary>The platform's owner link for the design style: binds <c>user.Design</c> when the host supplies a catalog.</summary>
internal sealed class UserDesignLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var services = context.Services;
        if (services.GetService<DesignStyleCatalog>() is { } catalog && context.Host.Features.Get<IUserData>() is not null)
        {
            context.Host.Features.Set<IUserDesign>(
                new UserDesign(context.Host, catalog, services.GetRequiredService<IOwnerChangePublisher>()));
        }
        return next();
    }
}

internal static class UserDesignRegistration
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>Adds the design style owner link to the user chain.</summary>
        internal ITayOsBuilder AddUserDesign() => tayOs.AddFeatureProvider<IUserFeatureContext, UserDesignLink>();
    }
}
