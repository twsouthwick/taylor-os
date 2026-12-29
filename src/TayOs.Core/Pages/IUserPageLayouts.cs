using TayOs.Models;
using TayOs.Services;

namespace TayOs.Pages;

/// <summary>
/// One owner's saved page layouts, one per page. A page without a saved layout uses its own default, so pages are
/// customized independently and saving one never changes another.
/// </summary>
public interface IUserPageLayouts
{
    /// <summary>Published for the owner after a page's layout is saved or reset, narrowed to that page's ID.</summary>
    static ChangeTopic Changed(string pageId) => new("page-layouts", pageId);

    /// <summary>Reads the page's saved layout, or null when the owner hasn't customized it or the saved layout can't be read.</summary>
    /// <exception cref="ArgumentException"><paramref name="pageId"/> isn't a valid page ID.</exception>
    Task<PageLayout?> GetAsync(string pageId, CancellationToken ct);

    /// <summary>Saves the page's layout. Saving the layout already saved changes nothing and publishes nothing.</summary>
    /// <exception cref="ArgumentException"><paramref name="pageId"/> isn't a valid page ID.</exception>
    Task SaveAsync(string pageId, PageLayout layout, CancellationToken ct);

    /// <summary>Removes the page's saved layout so it shows its default again.</summary>
    /// <exception cref="ArgumentException"><paramref name="pageId"/> isn't a valid page ID.</exception>
    Task ResetAsync(string pageId, CancellationToken ct);
}

public static class UserPageLayoutsExtensions
{
    extension(ITayOsUser user)
    {
        public IUserPageLayouts PageLayouts => user.Features.Get<IUserPageLayouts>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with page layout storage.");
    }
}
