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

internal sealed class UserPageLayouts(ITayOsUser user, IUserPageStore store, IOwnerChangePublisher changes, ILogger logger)
    : IUserPageLayouts
{
    public async Task<PageLayout?> GetAsync(string pageId, CancellationToken ct)
    {
        RequirePageId(pageId);
        var saved = await store.ReadAsync(user, (pages, ct) => pages.ReadLayoutAsync(pageId, ct), ct);
        return ReadSaved(saved, pageId, logger);
    }

    public async Task SaveAsync(string pageId, PageLayout layout, CancellationToken ct)
    {
        RequirePageId(pageId);
        ArgumentNullException.ThrowIfNull(layout);

        var isCustom = await store.WriteAsync(user, async (pages, ct) =>
        {
            var saved = await pages.ReadLayoutAsync(pageId, ct);
            if (saved is not null && PageLayout.TryParse(saved, out var current) && layout.Equals(current))
                return (bool?)null;
            pages.SaveLayout(pageId, layout.ToJson());
            return await pages.FindAsync(pageId, ct) is not null;
        }, ct);
        Publish(pageId, isCustom);
    }

    public async Task ResetAsync(string pageId, CancellationToken ct)
    {
        RequirePageId(pageId);

        var isCustom = await store.WriteAsync(user, async (pages, ct) =>
        {
            if (await pages.ReadLayoutAsync(pageId, ct) is null)
                return (bool?)null;
            pages.DeleteLayout(pageId);
            return await pages.FindAsync(pageId, ct) is not null;
        }, ct);
        Publish(pageId, isCustom);
    }

    // isCustom is null when nothing was saved.
    private void Publish(string pageId, bool? isCustom)
    {
        if (isCustom is null)
            return;
        changes.Publish(user.Id, IUserPageLayouts.Changed(pageId));
        if (isCustom.Value)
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

/// <summary>The platform's owner link for page layouts: binds <c>user.PageLayouts</c> when the user has page storage.</summary>
internal sealed class UserPageLayoutsLink(IUserPageStore store, IOwnerChangePublisher changes, ILoggerFactory? loggers = null)
    : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (UserPageDbStore.Serves(store, context.Host))
        {
            var logger = loggers?.CreateLogger<UserPageLayouts>() ?? NullLogger<UserPageLayouts>.Instance;
            context.Host.Features.Set<IUserPageLayouts>(new UserPageLayouts(context.Host, store, changes, logger));
        }
        return next();
    }
}
