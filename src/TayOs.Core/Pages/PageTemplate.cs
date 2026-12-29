namespace TayOs.Pages;

/// <summary>
/// A code-defined starting point for an owner's page, registered by the module or pane that owns it. A page made from a
/// template keeps its ID, so it can be reset to the template's title, icon, style and layout.
/// </summary>
/// <param name="Id">A stable ID that's also a valid page ID. A starter page copied into an owner's pages uses it as its ID.</param>
public sealed record PageTemplate(string Id, string Title, string IconId, string LayoutStyleId)
{
    /// <summary>Whether each owner gets a copy on first use. Templates added later appear only in the New page picker.</summary>
    public bool IsStarter { get; init; }

    /// <summary>The layout a page from this template starts with, or null when the template's renderer supplies it.</summary>
    public PageLayout? Layout { get; init; }

    /// <summary>Throws when the ID, title, icon or style isn't valid for a page.</summary>
    public void Validate()
    {
        if (!PageLayout.IsValidPageId(Id))
            throw new ArgumentException($"Page template ID '{Id}' isn't a valid page ID.", nameof(Id));
        if (string.IsNullOrWhiteSpace(Title) || Title.Trim().Length > IUserPages.MaxTitleLength || Title.Any(char.IsControl))
            throw new ArgumentException($"Page template '{Id}' needs a title of 1 to {IUserPages.MaxTitleLength} characters.", nameof(Title));
        if (PageIcons.Find(IconId) is null)
            throw new ArgumentException($"Page template '{Id}' uses an icon that isn't available.", nameof(IconId));
        if (PageLayoutStyles.Find(LayoutStyleId) is null)
            throw new ArgumentException($"Page template '{Id}' uses a layout style that isn't available.", nameof(LayoutStyleId));
    }
}
