namespace TayOs.Pages;

/// <summary>A built-in presentation for the shared page layout renderer.</summary>
public sealed class PageLayoutStyle
{
    internal PageLayoutStyle(string id, string displayName) => (Id, DisplayName) = (id, displayName);

    public string Id { get; }
    public string DisplayName { get; }
    public string CssClass => $"page-style-{Id}";
}

public static class PageLayoutStyles
{
    public const int MaxIdLength = 64;

    public static IReadOnlyList<PageLayoutStyle> All { get; } = Array.AsReadOnly<PageLayoutStyle>([
        new("grid", "Grid"),
        new("newspaper", "Newspaper"),
        new("dashboard", "Dashboard"),
        new("focus", "Focus"),
    ]);

    public static PageLayoutStyle Default => All[0];

    public static PageLayoutStyle? Find(string? id) => All.FirstOrDefault(style => style.Id == id);
}

/// <summary>A built-in icon rendered as text; only its ID is stored.</summary>
public sealed record PageIcon(string Id, string DisplayName, string Glyph);

public static class PageIcons
{
    public const int MaxIdLength = 64;

    public static IReadOnlyList<PageIcon> All { get; } = Array.AsReadOnly<PageIcon>([
        new("page", "Page", "\u25A1"),
        new("clock", "Clock", "\u25F7"),
        new("paper", "Paper", "\u25A4"),
        new("grid", "Grid", "\u25A6"),
        new("star", "Star", "\u2726"),
    ]);

    public static PageIcon? Find(string? id) => All.FirstOrDefault(icon => icon.Id == id);
}
