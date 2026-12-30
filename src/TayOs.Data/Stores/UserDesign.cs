using Microsoft.EntityFrameworkCore;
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

internal sealed class UserDisplayPreferences(ITayOsUser user, IDashboardPreferenceStore store, IOwnerChangePublisher changes)
    : IUserDisplayPreferences
{
    public async Task<DisplayPreferences> GetAsync(CancellationToken ct)
    {
        var saved = await store.ReadAsync(user, ct);
        return new(saved.Theme is { } theme && DashboardTheme.IsAvailable(theme) ? theme : DashboardTheme.DefaultId,
            saved.DisplayTimeZone is { } zoneId && TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone) ? zone : null);
    }

    public Task SetThemeAsync(string themeId, CancellationToken ct)
    {
        if (!DashboardTheme.IsAvailable(themeId))
            throw new UnknownDisplayPreferenceException("That theme isn't available.");
        return UpdateAsync(saved => saved.Theme == themeId ? null : saved with { Theme = themeId }, ct);
    }

    public Task SetTimeZoneAsync(string? zoneId, CancellationToken ct)
    {
        if (zoneId is not null && !DisplayPreferences.TimeZones.Any(zone => zone.Id == zoneId))
            throw new UnknownDisplayPreferenceException("That display time zone isn't available.");
        return UpdateAsync(saved => saved.DisplayTimeZone == zoneId ? null : saved with { DisplayTimeZone = zoneId }, ct);
    }

    private async Task UpdateAsync(Func<SavedDashboardPreferences, SavedDashboardPreferences?> update, CancellationToken ct)
    {
        if (await store.UpdateAsync(user, update, ct))
            changes.Publish(user.Id, IUserDisplayPreferences.Changed);
    }
}

internal sealed class UserDesign(ITayOsUser user, DesignStyleCatalog catalog, IDashboardPreferenceStore store,
    IOwnerChangePublisher changes) : IUserDesign
{
    public IReadOnlyList<DesignStyle> Styles => catalog.Styles;

    public async Task<DesignStyle> GetAsync(CancellationToken ct) => catalog.Resolve((await store.ReadAsync(user, ct)).DesignStyle);

    public async Task SetAsync(string styleId, CancellationToken ct)
    {
        var style = catalog.Find(styleId) ?? throw new UnknownDesignStyleException(styleId);
        if (await store.UpdateAsync(user, saved => saved.DesignStyle == style.Id ? null : saved with { DesignStyle = style.Id }, ct))
            changes.Publish(user.Id, IUserDesign.Changed);
    }
}

/// <summary>The default <see cref="IDashboardPreferenceStore"/>, over the user's platform database.</summary>
internal sealed class DashboardPreferenceDbStore : IDashboardPreferenceStore
{
    public async Task<SavedDashboardPreferences> ReadAsync(ITayOsUser user, CancellationToken ct)
    {
        await using var db = await user.Data.CreatePlatformDbContextAsync(ct);
        return await db.DashboardPreferences
            .Select(row => new SavedDashboardPreferences(row.DesignStyle, row.Theme, row.DisplayTimeZone))
            .SingleOrDefaultAsync(ct) ?? SavedDashboardPreferences.None;
    }

    public async Task<bool> UpdateAsync(ITayOsUser user, Func<SavedDashboardPreferences, SavedDashboardPreferences?> update,
        CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var row = await db.DashboardPreferences.SingleOrDefaultAsync(ct);
        var next = update(row is null ? SavedDashboardPreferences.None : new(row.DesignStyle, row.Theme, row.DisplayTimeZone));
        if (next is null)
            return false;

        if (row is null)
        {
            row = new DashboardPreference { OwnerId = user.Id };
            db.DashboardPreferences.Add(row);
        }
        row.DesignStyle = next.DesignStyle;
        row.Theme = next.Theme;
        row.DisplayTimeZone = next.DisplayTimeZone;
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        return true;
    }
}

/// <summary>Binds the platform's owner-scoped dashboard preferences.</summary>
internal sealed class UserDesignLink(IDashboardPreferenceStore store, IOwnerChangePublisher changes, DesignStyleCatalog? catalog = null)
    : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (store is not DashboardPreferenceDbStore || context.Host.Features.Get<IUserData>() is not null)
        {
            context.Host.Features.Set<IUserDisplayPreferences>(new UserDisplayPreferences(context.Host, store, changes));
            if (catalog is not null)
                context.Host.Features.Set<IUserDesign>(new UserDesign(context.Host, catalog, store, changes));
        }
        return next();
    }
}
