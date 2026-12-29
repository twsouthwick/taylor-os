using TayOs.Models;
using TayOs.Services;

namespace TayOs.Pages;

/// <summary>An owner's custom page, including its saved arrangement.</summary>
public sealed record CustomPage(string Id, string Title, string IconId, string LayoutStyleId, int Order, bool IsHidden, PageLayout Layout)
{
    /// <summary>The template the page was made from, or null for a blank page.</summary>
    public string? TemplateId { get; init; }
}

/// <summary>One owner's custom pages. Layout edits continue to use <c>user.PageLayouts</c> with the page ID.</summary>
public interface IUserPages
{
    const int MaxPages = 20;
    const int MaxTitleLength = 120;

    /// <summary>Published after a custom page or its saved layout changes.</summary>
    static ChangeTopic Changed { get; } = new("custom-pages");

    /// <summary>The registered page templates in registration order, including templates that aren't starters.</summary>
    IReadOnlyList<PageTemplate> Templates { get; }

    /// <summary>
    /// Lists all custom pages, including hidden pages, in their saved order. On the owner's first use, the starter
    /// templates are copied in ahead of any existing pages.
    /// </summary>
    Task<IReadOnlyList<CustomPage>> ListAsync(CancellationToken ct);

    /// <summary>Reads one custom page by ID, or null if it doesn't exist for this owner.</summary>
    Task<CustomPage?> GetAsync(string pageId, CancellationToken ct);

    /// <summary>Appends a visible page with a new stable ID and saves its layout.</summary>
    /// <exception cref="InvalidOperationException">The owner already has the maximum number of pages.</exception>
    Task<CustomPage> CreateAsync(string title, string iconId, string layoutStyleId, PageLayout layout, CancellationToken ct);

    /// <summary>
    /// Appends a visible page made from <paramref name="templateId"/>. It uses the template's ID when no page has it, and a
    /// new stable ID otherwise. Until its layout is edited, the
    /// page shows the template's layout.
    /// </summary>
    /// <exception cref="ArgumentException">The template isn't registered or the details aren't valid.</exception>
    /// <exception cref="InvalidOperationException">The owner already has the maximum number of pages.</exception>
    Task<CustomPage> CreateFromTemplateAsync(string templateId, string title, string iconId, string layoutStyleId, CancellationToken ct);

    /// <summary>Restores a template page's title, icon, style and layout from its template. Its order and hidden flag stay.</summary>
    /// <exception cref="KeyNotFoundException">The page doesn't exist for this owner.</exception>
    /// <exception cref="InvalidOperationException">The page wasn't made from a registered template.</exception>
    Task ResetAsync(string pageId, CancellationToken ct);

    /// <summary>Changes page metadata and moves it to the zero-based position <paramref name="order"/> without changing its layout.</summary>
    /// <exception cref="KeyNotFoundException">The page doesn't exist for this owner.</exception>
    /// <exception cref="InvalidOperationException">The change would hide the last visible page.</exception>
    Task UpdateAsync(string pageId, string title, string iconId, string layoutStyleId, int order, bool isHidden, CancellationToken ct);

    /// <summary>Deletes the page and its layout. A page that doesn't exist for this owner is left alone.</summary>
    /// <exception cref="InvalidOperationException">The change would delete the last visible page.</exception>
    Task DeleteAsync(string pageId, CancellationToken ct);
}

public static class UserPagesExtensions
{
    extension(ITayOsUser user)
    {
        public IUserPages Pages => user.Features.Get<IUserPages>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with custom page storage.");
    }
}
