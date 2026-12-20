using TayOs.Calendar;
using TayOs.Mail;
using TayOs.Services.News;

namespace TayOs.Services.AgentRuns;

internal sealed record RecentItemsArguments(int? Limit = null)
{
    internal const int MaxItems = 10;
    internal int Count => Limit ?? 5;
}

internal sealed record AgentExcerpt(string Reference, string Title, DateTimeOffset? Timestamp, string? Excerpt = null);

internal sealed record AgentExcerpts(AgentExcerpt[] UntrustedSourceItems)
{
    private const int MaxTitle = 160;
    private const int MaxExcerpt = 400;
    private const int MaxReference = 1024;

    internal static AgentExcerpt Item(string reference, string title, DateTimeOffset? timestamp, string? excerpt = null) =>
        new(reference, CopilotReplies.Clean(title, MaxTitle), timestamp,
            excerpt is null ? null : CopilotReplies.Clean(excerpt, MaxExcerpt));

    internal static bool Valid(AgentExcerpts result) => result.UntrustedSourceItems.Length <= RecentItemsArguments.MaxItems
        && result.UntrustedSourceItems.All(item => item.Reference.Length is > 0 and <= MaxReference
            && !item.Reference.Any(char.IsControl) && item.Title.Length <= MaxTitle && item.Excerpt?.Length is not > MaxExcerpt);
}

internal sealed class ReadAgentMail(IMailContentSource mail) : IAgentToolHandler<AgentAccountResource, RecentItemsArguments, AgentExcerpts>
{
    public async Task<AgentExcerpts> ReadAsync(AgentToolContext<AgentAccountResource> context, RecentItemsArguments arguments,
        CancellationToken ct) => new([.. (await mail.ReadMessagesAsync(context.Resource.Alias, arguments.Count, ct))
            .Take(arguments.Count).Select(message => AgentExcerpts.Item(message.Id, message.Subject, message.ReceivedAt, message.Body))]);
}

internal sealed class ReadAgentNews(NewsSubscriptionStore news) : IAgentToolHandler<AgentFeedResource, RecentItemsArguments, AgentExcerpts>
{
    public async Task<AgentExcerpts> ReadAsync(AgentToolContext<AgentFeedResource> context, RecentItemsArguments arguments,
        CancellationToken ct) => new([.. (await news.ReadModelFeedExcerptsAsync(context.Resource.FeedId, arguments.Count, ct))
            .Select(entry => AgentExcerpts.Item(entry.Key, entry.Title, entry.Timestamp, entry.Excerpt))]);
}

internal sealed class ReadAgentCalendar(ICalendarAgenda agenda, TimeProvider clock)
    : IAgentToolHandler<AgentCalendarResource, RecentItemsArguments, AgentExcerpts>
{
    public async Task<AgentExcerpts> ReadAsync(AgentToolContext<AgentCalendarResource> context, RecentItemsArguments arguments,
        CancellationToken ct)
    {
        var selected = context.Resource;
        var calendar = await agenda.ReadIncludedCalendarAsync(selected.AccountAlias, selected.CalendarId, ct)
            ?? throw AgentRunToolBindings.AccessChanged();
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        return new([.. calendar.Events.Where(item => !item.IsCancelled && (item.AllDayEnd is { } end ? end > today : item.End > now))
            .OrderBy(item => item.Start).ThenBy(item => item.Id, StringComparer.Ordinal).Take(arguments.Count)
            .Select(item => AgentExcerpts.Item(item.Id, item.Title, item.Start))]);
    }
}

internal static class AgentReadToolRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddAgentReadTools() =>
            builder.AddAgentTool<ReadAgentMail, AgentAccountResource, RecentItemsArguments, AgentExcerpts>(
                "tayos.mail", "Read recent synced Inbox excerpts from the selected mailbox. Limit 1-10, default 5.",
                ValidLimit, AgentExcerpts.Valid)
            .AddAgentTool<ReadAgentNews, AgentFeedResource, RecentItemsArguments, AgentExcerpts>(
                "tayos.news", "Read recent saved public News excerpts from the selected feed. Limit 1-10, default 5.",
                ValidLimit, AgentExcerpts.Valid)
            .AddAgentTool<ReadAgentCalendar, AgentCalendarResource, RecentItemsArguments, AgentExcerpts>(
                "tayos.calendar", "Read upcoming events from the selected calendar's saved agenda. Limit 1-10, default 5.",
                ValidLimit, AgentExcerpts.Valid);
    }

    private static bool ValidLimit(RecentItemsArguments args) => args.Count is >= 1 and <= RecentItemsArguments.MaxItems;
}
