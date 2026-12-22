namespace TayOs.Models;

/// <summary>
/// An extensible change category, optionally narrowed to one connection alias. Both are case-sensitive. The platform's
/// topics are defined here; a module's topics, such as mail's Inbox, sit with its contracts.
/// </summary>
public sealed record ChangeTopic(string Name, string? Alias = null)
{
    public static ChangeTopic Jobs { get; } = new("jobs");
    public static ChangeTopic AgentDefinitions { get; } = new("agent-definitions");
    public static ChangeTopic AgentSchedules { get; } = new("agent-schedules");
    public static ChangeTopic News { get; } = new("news");
    public static ChangeTopic FeedSources { get; } = new("feed-sources");
    public static ChangeTopic TodayPaperSchedule { get; } = new("today-paper-schedule");

    public static ChangeTopic Account(string? alias = null) => new("account", alias);
}
