using TayOs.Models;

namespace TayOs.Services;

/// <summary>A dashboard design style. The ID is stable preference data and the <c>data-design</c> value on the document.</summary>
public sealed record DesignStyle(string Id, string DisplayName);

/// <summary>
/// The design styles the host offers, loaded from its static data-only catalog. The first style is the default, used for
/// a missing or unrecognized preference. Code treats style IDs as data and never lists or switches on them.
/// </summary>
public sealed class DesignStyleCatalog
{
    private readonly Dictionary<string, DesignStyle> _byId;

    public DesignStyleCatalog(IEnumerable<DesignStyle> styles)
    {
        Styles = [.. styles];
        if (Styles.Count == 0)
            throw new ArgumentException("The design style catalog must list at least one style.", nameof(styles));
        _byId = new(StringComparer.Ordinal);
        foreach (var style in Styles)
        {
            if (string.IsNullOrWhiteSpace(style.Id) || style.Id.Length > MaxIdLength || !style.Id.All(IsIdCharacter))
                throw new ArgumentException($"The design style ID '{style.Id}' must be 1-{MaxIdLength} lowercase letters, digits or hyphens.",
                    nameof(styles));
            if (string.IsNullOrWhiteSpace(style.DisplayName))
                throw new ArgumentException($"The design style '{style.Id}' needs a display name.", nameof(styles));
            if (!_byId.TryAdd(style.Id, style))
                throw new ArgumentException($"The design style '{style.Id}' is listed more than once.", nameof(styles));
        }
    }

    public const int MaxIdLength = 64;

    public IReadOnlyList<DesignStyle> Styles { get; }

    public DesignStyle Default => Styles[0];

    public DesignStyle? Find(string? id) => id is not null && _byId.TryGetValue(id, out var style) ? style : null;

    /// <summary>Gets the saved style, or the default when it is missing or no longer offered.</summary>
    public DesignStyle Resolve(string? id) => Find(id) ?? Default;

    private static bool IsIdCharacter(char c) => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-';
}

/// <summary>One owner's saved dashboard design style, which follows them across browsers and devices.</summary>
public interface IUserDesign
{
    /// <summary>Published for the owner after a changed design style commits.</summary>
    static ChangeTopic Changed { get; } = new("design-style");

    /// <summary>The styles the owner can choose from, in picker order.</summary>
    IReadOnlyList<DesignStyle> Styles { get; }

    /// <summary>Reads the owner's effective style: the saved one, or the default when none is saved or it is no longer offered.</summary>
    Task<DesignStyle> GetAsync(CancellationToken ct);

    /// <summary>Saves the owner's style.</summary>
    /// <exception cref="UnknownDesignStyleException">The catalog doesn't offer <paramref name="styleId"/>; nothing is saved.</exception>
    Task SetAsync(string styleId, CancellationToken ct);
}

public sealed class UnknownDesignStyleException(string? styleId)
    : ArgumentException("That design style isn't available.", nameof(styleId))
{
    public string? StyleId { get; } = styleId;
}

public static class UserDesignExtensions
{
    extension(ITayOsUser user)
    {
        public IUserDesign Design => user.Features.Get<IUserDesign>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with a design style catalog.");
    }
}
