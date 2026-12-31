using TayOs.Ai;
using TayOs.Models;

namespace TayOs.Plugins;

public sealed record RecentItemsArguments(int? Limit = null)
{
    internal const int MaxItems = 10;

    public int GetCount() => Limit ?? 5;
    public static bool Valid(RecentItemsArguments args) => args.GetCount() is >= 1 and <= MaxItems;
}

public sealed record AgentExcerpt(string Reference, string Title, DateTimeOffset? Timestamp, string? Excerpt = null);

/// <summary>A bounded excerpt for the model and a separate citation link for the host.</summary>
public sealed record AgentReadItem(AgentExcerpt Excerpt, string? Link = null)
{
    /// <summary>Marks an item that must never reach the model, such as presence or health detail. The host drops it.</summary>
    public bool Sensitive { get; init; }

    public SourceAttribution Source(string category)
    {
        var source = new SourceAttribution($"{category}: {Excerpt.Title}", Link);
        return source with { Url = source.SafeLink()?.AbsoluteUri };
    }
}

public sealed record AgentExcerpts(AgentExcerpt[] UntrustedSourceItems)
{
    private const int MaxTitle = 160;
    private const int MaxExcerpt = 400;
    private const int MaxReference = 1024;

    public static AgentExcerpt Item(string reference, string title, DateTimeOffset? timestamp, string? excerpt = null) =>
        new(reference, AiJobReplies.Clean(title, MaxTitle), timestamp,
            excerpt is null ? null : AiJobReplies.Clean(excerpt, MaxExcerpt));

    public static bool Valid(AgentExcerpts result) => result.UntrustedSourceItems is { Length: <= RecentItemsArguments.MaxItems }
        && result.UntrustedSourceItems.All(item => item?.Reference is { Length: > 0 and <= MaxReference }
            && !item.Reference.Any(char.IsControl) && item.Title is { Length: <= MaxTitle } && item.Excerpt?.Length is not > MaxExcerpt);
}
