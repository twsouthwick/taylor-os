using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Pages;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

/// <summary>One owner's saved layout for one page. A missing row means the page shows its default.</summary>
internal sealed class PageLayoutRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string PageId { get; set; } = null!;
    public string Layout { get; set; } = null!;
}

internal sealed class UserPageLayouts(ITayOsUser user, IOwnerChangePublisher changes, ILogger logger) : IUserPageLayouts
{
    public async Task<PageLayout?> GetAsync(string pageId, CancellationToken ct)
    {
        RequirePageId(pageId);
        await using var db = await user.Data.CreatePlatformDbContextAsync(ct);
        var saved = await db.PageLayouts.Where(row => row.PageId == pageId).Select(row => row.Layout).SingleOrDefaultAsync(ct);
        return ReadSaved(saved, pageId, logger);
    }

    public async Task SaveAsync(string pageId, PageLayout layout, CancellationToken ct)
    {
        RequirePageId(pageId);
        ArgumentNullException.ThrowIfNull(layout);

        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var row = await db.PageLayouts.SingleOrDefaultAsync(row => row.PageId == pageId, ct);
        if (row is not null && PageLayout.TryParse(row.Layout, out var saved) && layout.Equals(saved))
            return;

        if (row is null)
            db.PageLayouts.Add(new PageLayoutRecord { OwnerId = user.Id, PageId = pageId, Layout = layout.ToJson() });
        else
            row.Layout = layout.ToJson();

        await CommitAsync(locked, pageId, ct);
    }

    public async Task ResetAsync(string pageId, CancellationToken ct)
    {
        RequirePageId(pageId);

        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var row = await db.PageLayouts.SingleOrDefaultAsync(row => row.PageId == pageId, ct);
        if (row is null)
            return;

        db.PageLayouts.Remove(row);
        await CommitAsync(locked, pageId, ct);
    }

    private async Task CommitAsync(OwnerLockedDbContext locked, string pageId, CancellationToken ct)
    {
        var db = locked.Db;
        var isCustom = await db.CustomPages.AnyAsync(page => page.Id == pageId, ct);
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(user.Id, IUserPageLayouts.Changed(pageId));
        if (isCustom)
            changes.Publish(user.Id, IUserPages.Changed);
    }

    internal static PageLayout? ReadSaved(string? saved, string pageId, ILogger logger)
    {
        if (saved is null)
            return null;
        if (PageLayout.TryParse(saved, out var layout))
            return layout;

        logger.LogWarning("The saved layout for page {PageId} couldn't be read; showing the page's default.", pageId);
        return null;
    }

    internal static void RequirePageId(string pageId)
    {
        if (!PageLayout.IsValidPageId(pageId))
            throw new ArgumentException("That page ID isn't valid.", nameof(pageId));
    }
}

/// <summary>The platform's owner link for page layouts: binds <c>user.PageLayouts</c> when the user has data storage.</summary>
internal sealed class UserPageLayoutsLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var services = context.Services;
        if (context.Host.Features.Get<IUserData>() is not null)
        {
            var logger = services.GetService<ILoggerFactory>()?.CreateLogger<UserPageLayouts>() ?? NullLogger<UserPageLayouts>.Instance;
            context.Host.Features.Set<IUserPageLayouts>(
                new UserPageLayouts(context.Host, services.GetRequiredService<IOwnerChangePublisher>(), logger));
        }
        return next();
    }
}

internal static class UserPageLayoutsRegistration
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>Adds the page layout owner link to the user chain.</summary>
        internal ITayOsBuilder AddUserPageLayouts() => tayOs.AddFeatureProvider<IUserFeatureContext, UserPageLayoutsLink>();
    }
}
