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
    public string? Theme { get; set; }
    public string? DisplayTimeZone { get; set; }
}

internal sealed class UserDisplayPreferences(ITayOsUser user, IOwnerChangePublisher changes) : IUserDisplayPreferences
{
    public async Task<DisplayPreferences> GetAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreatePlatformDbContextAsync(ct);
        var saved = await db.DashboardPreferences.Select(row => new { row.Theme, row.DisplayTimeZone }).SingleOrDefaultAsync(ct);
        return new(saved?.Theme is { } theme && DashboardTheme.IsAvailable(theme) ? theme : DashboardTheme.DefaultId,
            saved?.DisplayTimeZone is { } zoneId && TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone) ? zone : null);
    }

    public Task SetThemeAsync(string themeId, CancellationToken ct)
    {
        if (!DashboardTheme.IsAvailable(themeId))
            throw new UnknownDisplayPreferenceException("That theme isn't available.");
        return UpdateAsync(row => row.Theme, (row, value) => row.Theme = value, themeId, ct);
    }

    public Task SetTimeZoneAsync(string? zoneId, CancellationToken ct)
    {
        if (zoneId is not null && !DisplayPreferences.TimeZones.Any(zone => zone.Id == zoneId))
            throw new UnknownDisplayPreferenceException("That display time zone isn't available.");
        return UpdateAsync(row => row.DisplayTimeZone, (row, value) => row.DisplayTimeZone = value, zoneId, ct);
    }

    private async Task UpdateAsync(Func<DashboardPreference, string?> read, Action<DashboardPreference, string?> write,
        string? value, CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var preference = await db.DashboardPreferences.SingleOrDefaultAsync(ct);
        if ((preference is null ? null : read(preference)) == value)
            return;
        if (preference is null)
        {
            preference = new DashboardPreference { OwnerId = user.Id };
            db.DashboardPreferences.Add(preference);
        }
        write(preference, value);
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(user.Id, IUserDisplayPreferences.Changed);
    }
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

/// <summary>Binds the platform's owner-scoped dashboard preferences.</summary>
internal sealed class UserDesignLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var services = context.Services;
        if (context.Host.Features.Get<IUserData>() is not null)
        {
            var changes = services.GetRequiredService<IOwnerChangePublisher>();
            context.Host.Features.Set<IUserDisplayPreferences>(new UserDisplayPreferences(context.Host, changes));
            if (services.GetService<DesignStyleCatalog>() is { } catalog)
                context.Host.Features.Set<IUserDesign>(new UserDesign(context.Host, catalog, changes));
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
