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
    public string? TemplateId { get; set; }
}

/// <summary>Marks an owner whose starter pages were copied in, so deleting them doesn't bring them back.</summary>
internal sealed class CustomPageSeedRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
}

/// <summary>An owner's custom page rules: details, templates, starters, the page cap, order and visibility.</summary>
internal sealed class UserPages(ITayOsUser user, IUserPageStore store, IOwnerChangePublisher changes,
    IReadOnlyList<PageTemplate> templates, ILogger logger) : IUserPages
{
    private bool _seeded;

    public IReadOnlyList<PageTemplate> Templates => templates;

    public async Task<IReadOnlyList<CustomPage>> ListAsync(CancellationToken ct)
    {
        await EnsureStartersAsync(ct);
        var entries = await store.ReadAsync(user, (pages, ct) => pages.ListAsync(ct), ct);
        return entries.Select(ToPage).ToArray();
    }

    public async Task<CustomPage?> GetAsync(string pageId, CancellationToken ct)
    {
        UserPageLayouts.RequirePageId(pageId);
        await EnsureStartersAsync(ct);
        var entry = await store.ReadAsync(user, (pages, ct) => pages.FindAsync(pageId, ct), ct);
        return entry is null ? null : ToPage(entry);
    }

    public Task<CustomPage> CreateAsync(string title, string iconId, string layoutStyleId, PageLayout layout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return AddAsync(title, iconId, layoutStyleId, layout, template: null, ct);
    }

    public Task<CustomPage> CreateFromTemplateAsync(string templateId, string title, string iconId, string layoutStyleId,
        CancellationToken ct) =>
        AddAsync(title, iconId, layoutStyleId, layout: null, FindTemplate(templateId)
            ?? throw new ArgumentException("That page template isn't available.", nameof(templateId)), ct);

    private async Task<CustomPage> AddAsync(string title, string iconId, string layoutStyleId, PageLayout? layout,
        PageTemplate? template, CancellationToken ct)
    {
        title = ValidateDetails(title, iconId, layoutStyleId);
        await EnsureStartersAsync(ct);

        var page = await store.WriteAsync(user, async (pages, ct) =>
        {
            var saved = await pages.ListAsync(ct);
            if (saved.Count >= IUserPages.MaxPages)
                throw new InvalidOperationException($"You can save at most {IUserPages.MaxPages} pages.");

            // A template's first page uses the template's ID, so a starter added again gets its routes back.
            var id = template is not null && !saved.Any(entry => entry.Page.Id == template.Id)
                ? template.Id : Guid.NewGuid().ToString("N");
            var page = new SavedPage(id, title, iconId, layoutStyleId, saved.Count, IsHidden: false, template?.Id);
            pages.SavePage(page);
            // A template page keeps no layout until it's edited, so it follows its template's layout.
            if (layout is not null)
                pages.SaveLayout(page.Id, layout.ToJson());
            return page;
        }, ct);
        changes.Publish(user.Id, IUserPages.Changed);
        changes.Publish(user.Id, IUserPageLayouts.Changed(page.Id));
        return ToPage(new SavedPageEntry(page, Layout: null)) with { Layout = layout ?? TemplateLayout(template) };
    }

    public async Task ResetAsync(string pageId, CancellationToken ct)
    {
        UserPageLayouts.RequirePageId(pageId);

        var hadLayout = await store.WriteAsync(user, async (pages, ct) =>
        {
            var entry = await pages.FindAsync(pageId, ct) ?? throw new KeyNotFoundException("That custom page doesn't exist.");
            var template = FindTemplate(entry.Page.TemplateId)
                ?? throw new InvalidOperationException("This page wasn't made from a template, so there's no default to restore.");

            pages.SavePage(entry.Page with
            {
                Title = template.Title.Trim(), IconId = template.IconId, LayoutStyleId = template.LayoutStyleId
            });
            if (entry.Layout is not null)
                pages.DeleteLayout(pageId);
            return entry.Layout is not null;
        }, ct);
        changes.Publish(user.Id, IUserPages.Changed);
        if (hadLayout)
            changes.Publish(user.Id, IUserPageLayouts.Changed(pageId));
    }

    // Copies the starter templates in once per owner, ahead of any pages the owner already has. A starter whose ID is
    // already a page is left alone. Starters don't count against the cap here: they replace the Today and Newspaper panes
    // an upgrading owner already had, along with any layouts saved for them, so an owner at the cap still gets them.
    private async Task EnsureStartersAsync(CancellationToken ct)
    {
        if (_seeded)
            return;
        var starters = templates.Where(template => template.IsStarter).ToArray();
        if (starters.Length == 0 || await store.ReadAsync(user, (pages, ct) => pages.IsSeededAsync(ct), ct))
        {
            _seeded = true;
            return;
        }

        // Seeding runs inside a read, and every reader seeds before it lists, so it publishes no change. A change here
        // would make an owner's first dashboard render discard the visibility it's still reading.
        await store.WriteAsync(user, async (pages, ct) =>
        {
            if (await pages.IsSeededAsync(ct))
                return true;

            var saved = (await pages.ListAsync(ct)).Select(entry => entry.Page).ToList();
            var added = starters.Where(template => !saved.Exists(page => page.Id == template.Id))
                .Select(template => new SavedPage(template.Id, template.Title.Trim(), template.IconId, template.LayoutStyleId,
                    Order: -1, IsHidden: false, template.Id))
                .ToList();
            SaveInOrder(pages, [.. added, .. saved]);
            pages.MarkSeeded();
            return true;
        }, ct);
        _seeded = true;
    }

    private PageTemplate? FindTemplate(string? templateId) =>
        templateId is null ? null : templates.FirstOrDefault(template => template.Id == templateId);

    private static PageLayout TemplateLayout(PageTemplate? template) => template?.Layout ?? PageLayout.Empty;

    public async Task UpdateAsync(string pageId, string title, string iconId, string layoutStyleId, int order, bool isHidden, CancellationToken ct)
    {
        UserPageLayouts.RequirePageId(pageId);
        title = ValidateDetails(title, iconId, layoutStyleId);

        var changed = await store.WriteAsync(user, async (pages, ct) =>
        {
            var saved = (await pages.ListAsync(ct)).Select(entry => entry.Page).ToList();
            var index = saved.FindIndex(page => page.Id == pageId);
            if (index < 0)
                throw new KeyNotFoundException("That custom page doesn't exist.");
            if (order < 0 || order >= saved.Count)
                throw new ArgumentOutOfRangeException(nameof(order), "That page position isn't valid.");

            var page = saved[index];
            if (isHidden)
                RequireAnotherVisiblePage(page, saved);
            if (page.Title == title && page.IconId == iconId && page.LayoutStyleId == layoutStyleId
                && page.IsHidden == isHidden && index == order)
                return false;

            var updated = page with { Title = title, IconId = iconId, LayoutStyleId = layoutStyleId, IsHidden = isHidden };
            saved.RemoveAt(index);
            saved.Insert(order, updated);
            SaveInOrder(pages, saved, always: updated);
            return true;
        }, ct);
        if (changed)
            changes.Publish(user.Id, IUserPages.Changed);
    }

    public async Task DeleteAsync(string pageId, CancellationToken ct)
    {
        UserPageLayouts.RequirePageId(pageId);

        var (deleted, hadLayout) = await store.WriteAsync(user, async (pages, ct) =>
        {
            var entries = await pages.ListAsync(ct);
            var entry = entries.FirstOrDefault(entry => entry.Page.Id == pageId);
            if (entry is null)
                return (false, false);
            var saved = entries.Select(entry => entry.Page).ToList();
            RequireAnotherVisiblePage(entry.Page, saved);

            if (entry.Layout is not null)
                pages.DeleteLayout(pageId);
            pages.DeletePage(pageId);
            saved.RemoveAll(page => page.Id == pageId);
            SaveInOrder(pages, saved);
            return (true, entry.Layout is not null);
        }, ct);
        if (deleted)
            changes.Publish(user.Id, IUserPages.Changed);
        if (hadLayout)
            changes.Publish(user.Id, IUserPageLayouts.Changed(pageId));
    }

    private CustomPage ToPage(SavedPageEntry entry)
    {
        var page = entry.Page;
        return new(page.Id, page.Title, page.IconId, page.LayoutStyleId, page.Order, page.IsHidden,
            UserPageLayouts.ReadSaved(entry.Layout, page.Id, logger) ?? TemplateLayout(FindTemplate(page.TemplateId)))
        {
            TemplateId = page.TemplateId
        };
    }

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

    private static void RequireAnotherVisiblePage(SavedPage page, List<SavedPage> pages)
    {
        if (!page.IsHidden && !pages.Exists(other => other.Id != page.Id && !other.IsHidden))
            throw new InvalidOperationException("Keep at least one page visible.");
    }

    // Numbers the pages from zero in list order and saves each page whose position changed, and always.
    private static void SaveInOrder(IUserPageWriter writer, List<SavedPage> pages, SavedPage? always = null)
    {
        for (var i = 0; i < pages.Count; i++)
        {
            if (pages[i].Order != i || ReferenceEquals(pages[i], always))
                writer.SavePage(pages[i] with { Order = i });
        }
    }
}

internal sealed class UserPagesLink(IUserPageStore store, IOwnerChangePublisher changes, IEnumerable<PageTemplate> templates,
    ILoggerFactory? loggers = null) : IFeatureProvider<IUserFeatureContext>
{
    private readonly PageTemplate[] _templates = [.. templates];

    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (UserPageDbStore.Serves(store, context.Host))
        {
            var logger = loggers?.CreateLogger<UserPages>() ?? NullLogger<UserPages>.Instance;
            context.Host.Features.Set<IUserPages>(new UserPages(context.Host, store, changes, _templates, logger));
        }
        return next();
    }
}
