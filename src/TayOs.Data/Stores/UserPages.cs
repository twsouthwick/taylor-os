using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Pages;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

internal sealed class CustomPageRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string Id { get; set; } = null!;
    public string Title { get; set; } = null!;
    public string IconId { get; set; } = null!;
    public string LayoutStyleId { get; set; } = null!;
    public int Order { get; set; }
    public bool IsHidden { get; set; }
}

internal sealed class UserPages(ITayOsUser user, IOwnerChangePublisher changes, ILogger logger) : IUserPages
{
    public async Task<IReadOnlyList<CustomPage>> ListAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreatePlatformDbContextAsync(ct);
        var rows = await WithLayouts(db.CustomPages, db).ToListAsync(ct);
        return rows.Select(row => ToPage(row.Page, row.Layout)).ToArray();
    }

    public async Task<CustomPage?> GetAsync(string pageId, CancellationToken ct)
    {
        UserPageLayouts.RequirePageId(pageId);
        await using var db = await user.Data.CreatePlatformDbContextAsync(ct);
        var row = await WithLayouts(db.CustomPages.Where(page => page.Id == pageId), db).SingleOrDefaultAsync(ct);
        return row is null ? null : ToPage(row.Page, row.Layout);
    }

    public async Task<CustomPage> CreateAsync(string title, string iconId, string layoutStyleId, PageLayout layout, CancellationToken ct)
    {
        title = ValidateDetails(title, iconId, layoutStyleId);
        ArgumentNullException.ThrowIfNull(layout);

        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var count = await db.CustomPages.CountAsync(ct);
        if (count >= IUserPages.MaxPages)
            throw new InvalidOperationException($"You can save at most {IUserPages.MaxPages} pages.");

        var page = new CustomPageRecord
        {
            OwnerId = user.Id,
            Id = Guid.NewGuid().ToString("N"),
            Title = title,
            IconId = iconId,
            LayoutStyleId = layoutStyleId,
            Order = count,
        };
        db.CustomPages.Add(page);
        db.PageLayouts.Add(new PageLayoutRecord { OwnerId = user.Id, PageId = page.Id, Layout = layout.ToJson() });
        await CommitAsync(locked, ct);
        changes.Publish(user.Id, IUserPageLayouts.Changed(page.Id));
        return new(page.Id, title, iconId, layoutStyleId, page.Order, page.IsHidden, layout);
    }

    public async Task UpdateAsync(string pageId, string title, string iconId, string layoutStyleId, int order, bool isHidden, CancellationToken ct)
    {
        UserPageLayouts.RequirePageId(pageId);
        title = ValidateDetails(title, iconId, layoutStyleId);

        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var pages = await Ordered(locked.Db.CustomPages).ToListAsync(ct);
        var index = pages.FindIndex(page => page.Id == pageId);
        if (index < 0)
            throw new KeyNotFoundException("That custom page doesn't exist.");
        if (order < 0 || order >= pages.Count)
            throw new ArgumentOutOfRangeException(nameof(order), "That page position isn't valid.");

        var page = pages[index];
        if (isHidden)
            RequireAnotherVisiblePage(page, pages);
        if (page.Title == title && page.IconId == iconId && page.LayoutStyleId == layoutStyleId
            && page.IsHidden == isHidden && index == order)
            return;

        page.Title = title;
        page.IconId = iconId;
        page.LayoutStyleId = layoutStyleId;
        page.IsHidden = isHidden;
        if (index != order)
        {
            pages.RemoveAt(index);
            pages.Insert(order, page);
            SetOrder(pages);
        }
        await CommitAsync(locked, ct);
    }

    public async Task DeleteAsync(string pageId, CancellationToken ct)
    {
        UserPageLayouts.RequirePageId(pageId);

        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var pages = await Ordered(db.CustomPages).ToListAsync(ct);
        var page = pages.Find(page => page.Id == pageId);
        if (page is null)
            return;
        RequireAnotherVisiblePage(page, pages);

        var layout = await db.PageLayouts.SingleOrDefaultAsync(row => row.PageId == pageId, ct);
        if (layout is not null)
            db.PageLayouts.Remove(layout);
        db.CustomPages.Remove(page);
        pages.Remove(page);
        SetOrder(pages);
        await CommitAsync(locked, ct);
        if (layout is not null)
            changes.Publish(user.Id, IUserPageLayouts.Changed(pageId));
    }

    private async Task CommitAsync(OwnerLockedDbContext locked, CancellationToken ct)
    {
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(user.Id, IUserPages.Changed);
    }

    private static IOrderedQueryable<CustomPageRecord> Ordered(IQueryable<CustomPageRecord> pages) =>
        pages.OrderBy(page => page.Order).ThenBy(page => page.Id);

    private static IQueryable<PageWithLayout> WithLayouts(IQueryable<CustomPageRecord> pages, TayOsDbContext db) =>
        from page in Ordered(pages.AsNoTracking())
        join layout in db.PageLayouts on new { page.OwnerId, PageId = page.Id } equals new { layout.OwnerId, layout.PageId } into layouts
        from layout in layouts.DefaultIfEmpty()
        select new PageWithLayout(page, layout.Layout);

    private CustomPage ToPage(CustomPageRecord page, string? layout) =>
        new(page.Id, page.Title, page.IconId, page.LayoutStyleId, page.Order, page.IsHidden,
            UserPageLayouts.ReadSaved(layout, page.Id, logger) ?? PageLayout.Empty);

    private sealed record PageWithLayout(CustomPageRecord Page, string? Layout);

    private static string ValidateDetails(string title, string iconId, string layoutStyleId)
    {
        ArgumentNullException.ThrowIfNull(title);
        var trimmed = title.Trim();
        if (trimmed.Length is 0 or > IUserPages.MaxTitleLength || title.Any(char.IsControl))
            throw new ArgumentException($"Use a page title of 1 to {IUserPages.MaxTitleLength} characters without control characters.", nameof(title));
        if (PageIcons.Find(iconId) is null)
            throw new ArgumentException("That page icon isn't available.", nameof(iconId));
        if (PageLayoutStyles.Find(layoutStyleId) is null)
            throw new ArgumentException("That page layout style isn't available.", nameof(layoutStyleId));
        return trimmed;
    }

    private static void RequireAnotherVisiblePage(CustomPageRecord page, List<CustomPageRecord> pages)
    {
        if (!page.IsHidden && !pages.Exists(other => other != page && !other.IsHidden))
            throw new InvalidOperationException("Keep at least one page visible.");
    }

    private static void SetOrder(List<CustomPageRecord> pages)
    {
        for (var i = 0; i < pages.Count; i++)
            pages[i].Order = i;
    }
}

internal sealed class UserPagesLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.Host.Features.Get<IUserData>() is not null)
        {
            var services = context.Services;
            var logger = services.GetService<ILoggerFactory>()?.CreateLogger<UserPages>() ?? NullLogger<UserPages>.Instance;
            context.Host.Features.Set<IUserPages>(
                new UserPages(context.Host, services.GetRequiredService<IOwnerChangePublisher>(), logger));
        }
        return next();
    }
}

internal static class UserPagesRegistration
{
    extension(ITayOsBuilder tayOs)
    {
        internal ITayOsBuilder AddUserPages() => tayOs.AddFeatureProvider<IUserFeatureContext, UserPagesLink>();
    }
}
