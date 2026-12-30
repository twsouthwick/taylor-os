using Microsoft.EntityFrameworkCore;
using TayOs.Pages;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

/// <summary>The default <see cref="IUserPageStore"/>, over the user's platform database.</summary>
internal sealed class UserPageDbStore : IUserPageStore
{
    /// <summary>Whether <paramref name="store"/> can serve <paramref name="user"/>: this store needs the user's data feature.</summary>
    internal static bool Serves(IUserPageStore store, ITayOsUser user) =>
        store is not UserPageDbStore || user.Features.Get<IUserData>() is not null;

    public async Task<T> ReadAsync<T>(ITayOsUser user, Func<IUserPageReader, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        await using var db = await user.Data.CreatePlatformDbContextAsync(ct);
        return await read(new Reader(db), ct);
    }

    public async Task<T> WriteAsync<T>(ITayOsUser user, Func<IUserPageWriter, CancellationToken, Task<T>> change, CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var writer = new Writer(locked.Db, user.Id);
        var result = await change(writer, ct);
        await writer.ApplyAsync(ct);
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        return result;
    }

    private class Reader(TayOsDbContext db) : IUserPageReader
    {
        protected TayOsDbContext Db => db;

        public Task<bool> IsSeededAsync(CancellationToken ct) => db.CustomPageSeeds.AnyAsync(ct);

        public async Task<IReadOnlyList<SavedPageEntry>> ListAsync(CancellationToken ct) =>
            await WithLayouts(db.CustomPages).ToListAsync(ct);

        public Task<SavedPageEntry?> FindAsync(string pageId, CancellationToken ct) =>
            WithLayouts(db.CustomPages.Where(page => page.Id == pageId)).SingleOrDefaultAsync(ct);

        public Task<string?> ReadLayoutAsync(string pageId, CancellationToken ct) =>
            db.PageLayouts.Where(row => row.PageId == pageId).Select(row => row.Layout).SingleOrDefaultAsync(ct);

        private IQueryable<SavedPageEntry> WithLayouts(IQueryable<CustomPageRecord> pages) =>
            from page in pages.AsNoTracking().OrderBy(page => page.Order).ThenBy(page => page.Id)
            join layout in db.PageLayouts.AsNoTracking() on new { page.OwnerId, PageId = page.Id }
                equals new { layout.OwnerId, layout.PageId } into layouts
            from layout in layouts.DefaultIfEmpty()
            select new SavedPageEntry(
                new SavedPage(page.Id, page.Title, page.IconId, page.LayoutStyleId, page.Order, page.IsHidden, page.TemplateId),
                layout.Layout);
    }

    // Records the change's writes and applies them to tracked rows when the change returns, so its reads see the state
    // from before them.
    private sealed class Writer(TayOsDbContext db, Guid ownerId) : Reader(db), IUserPageWriter
    {
        private readonly Dictionary<string, SavedPage?> _pages = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _layouts = new(StringComparer.Ordinal);
        private bool _seeded;

        public void SavePage(SavedPage page) => _pages[page.Id] = page;
        public void DeletePage(string pageId) => _pages[pageId] = null;
        public void SaveLayout(string pageId, string layout) => _layouts[pageId] = layout;
        public void DeleteLayout(string pageId) => _layouts[pageId] = null;
        public void MarkSeeded() => _seeded = true;

        public async Task ApplyAsync(CancellationToken ct)
        {
            if (_pages.Count > 0)
            {
                var ids = _pages.Keys.ToArray();
                var rows = await Db.CustomPages.Where(page => ids.Contains(page.Id)).ToDictionaryAsync(page => page.Id, ct);
                foreach (var (id, page) in _pages)
                {
                    rows.TryGetValue(id, out var row);
                    if (page is null)
                    {
                        if (row is not null)
                            Db.CustomPages.Remove(row);
                        continue;
                    }
                    if (row is null)
                    {
                        row = new CustomPageRecord { OwnerId = ownerId, Id = id };
                        Db.CustomPages.Add(row);
                    }
                    row.Title = page.Title;
                    row.IconId = page.IconId;
                    row.LayoutStyleId = page.LayoutStyleId;
                    row.Order = page.Order;
                    row.IsHidden = page.IsHidden;
                    row.TemplateId = page.TemplateId;
                }
            }

            if (_layouts.Count > 0)
            {
                var ids = _layouts.Keys.ToArray();
                var rows = await Db.PageLayouts.Where(row => ids.Contains(row.PageId)).ToDictionaryAsync(row => row.PageId, ct);
                foreach (var (pageId, layout) in _layouts)
                {
                    rows.TryGetValue(pageId, out var row);
                    if (layout is null)
                    {
                        if (row is not null)
                            Db.PageLayouts.Remove(row);
                    }
                    else if (row is null)
                        Db.PageLayouts.Add(new PageLayoutRecord { OwnerId = ownerId, PageId = pageId, Layout = layout });
                    else
                        row.Layout = layout;
                }
            }

            if (_seeded)
                Db.CustomPageSeeds.Add(new CustomPageSeedRecord { OwnerId = ownerId });
        }
    }
}
