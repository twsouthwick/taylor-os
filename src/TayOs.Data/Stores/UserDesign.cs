using Microsoft.EntityFrameworkCore;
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
