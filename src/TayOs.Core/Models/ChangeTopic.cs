namespace TayOs.Models;

/// <summary>An extensible change category, optionally narrowed to one connection alias. Both are case-sensitive.</summary>
public sealed record ChangeTopic(string Name, string? Alias = null)
{
    public static ChangeTopic Jobs { get; } = new("jobs");
    public static ChangeTopic News { get; } = new("news");
    public static ChangeTopic FeedSources { get; } = new("feed-sources");

    public static ChangeTopic Inbox(string? alias = null) => new("inbox", alias);
    public static ChangeTopic Calendar(string? alias = null) => new("calendar", alias);
    public static ChangeTopic Account(string? alias = null) => new("account", alias);
}
