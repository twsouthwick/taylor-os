using TayOs.Calendar;
using TayOs.Mail;
using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Services.AgentRuns;

internal sealed record RecentItemsArguments(int? Limit = null)
{
    internal const int MaxItems = 10;
    internal int Count => Limit ?? 5;
}

internal sealed record AgentExcerpt(string Reference, string Title, DateTimeOffset? Timestamp, string? Excerpt = null);

internal sealed record AgentReadItem(AgentExcerpt Excerpt, string? Link = null)
{
    internal AgentRunSource Source(string category)
    {
        var source = new AgentRunSource($"{category}: {Excerpt.Title}", Link);
        return source with { Url = source.SafeLink()?.AbsoluteUri };
    }
}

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

internal sealed class ReadAgentMail(IMailContentSource? mail = null, ITayOsUser? user = null)
    : IAgentToolHandler<AgentAccountResource, RecentItemsArguments, AgentExcerpts>
{
    public async Task<AgentExcerpts> ReadAsync(AgentToolContext<AgentAccountResource> context, RecentItemsArguments arguments,
        CancellationToken ct) => new([.. (await ReadItemsAsync(context.Resource, arguments, false, ct)).Select(item => item.Excerpt)]);

    internal async Task<AgentReadItem[]> ReadItemsAsync(AgentAccountResource resource, RecentItemsArguments arguments,
        bool includeLinks, CancellationToken ct)
    {
        var source = mail ?? throw AgentRunToolBindings.AccessChanged();
        var messages = await source.ReadMessagesAsync(resource.Alias, arguments.Count, ct);
        var account = includeLinks && user is not null ? await user.Accounts.GetAsync(resource.Alias, ct) : null;
        var links = account?.Features.Get<IMessageLinkFeature>();
        return [.. messages.Take(arguments.Count).Select(message => new AgentReadItem(
            AgentExcerpts.Item(message.Id, message.Subject, message.ReceivedAt, message.Body),
            message.ProviderMessageId is { } id ? links?.WebLink(id) : null))];
    }
}

internal sealed class ReadAgentNews(INewsAgentFeeds? news = null) : IAgentToolHandler<AgentFeedResource, RecentItemsArguments, AgentExcerpts>
{
    public async Task<AgentExcerpts> ReadAsync(AgentToolContext<AgentFeedResource> context, RecentItemsArguments arguments,
        CancellationToken ct) => new([.. (await ReadItemsAsync(context.Resource, arguments, ct)).Select(item => item.Excerpt)]);

    internal async Task<AgentReadItem[]> ReadItemsAsync(AgentFeedResource resource, RecentItemsArguments arguments,
        CancellationToken ct) => news is null ? [] : [.. (await news.ReadExcerptsAsync(resource.FeedId, arguments.Count, ct))
            .Select(entry => new AgentReadItem(AgentExcerpts.Item(entry.Key, entry.Title, entry.Timestamp, entry.Excerpt), entry.Url))];
}

internal sealed class ReadAgentCalendar(TimeProvider clock, ICalendarAgenda? agenda = null)
    : IAgentToolHandler<AgentCalendarResource, RecentItemsArguments, AgentExcerpts>
{
    public async Task<AgentExcerpts> ReadAsync(AgentToolContext<AgentCalendarResource> context, RecentItemsArguments arguments,
        CancellationToken ct) => new([.. (await ReadItemsAsync(context.Resource, arguments, ct)).Select(item => item.Excerpt)]);

    internal async Task<AgentReadItem[]> ReadItemsAsync(AgentCalendarResource selected, RecentItemsArguments arguments,
        CancellationToken ct)
    {
        var source = agenda ?? throw AgentRunToolBindings.AccessChanged();
        var selection = await source.ReadIncludedCalendarAsync(selected.AccountAlias, selected.CalendarId, ct)
            ?? throw AgentRunToolBindings.AccessChanged();
        var now = clock.GetUtcNow();
        // Adapters preserve shifted end instants and represent date-only bounds as exclusive UTC midnights.
        return [.. selection.Calendar.Events.Where(item => !item.IsCancelled && item.End > now)
            .OrderBy(item => item.Start).ThenBy(item => item.Id, StringComparer.Ordinal).Take(arguments.Count)
            .Select(item => new AgentReadItem(AgentExcerpts.Item(item.Id, item.Title, item.Start), item.WebLink))];
    }
}

internal static class AgentReadToolRegistration
{
    internal const string Mail = "tayos.mail";
    internal const string News = "tayos.news";
    internal const string Calendar = "tayos.calendar";

    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddAgentReadTools() =>
            builder.AddAgentTool<ReadAgentMail, AgentAccountResource, RecentItemsArguments, AgentExcerpts>(
                Mail, "Read recent synced Inbox excerpts from the selected mailbox. Limit 1-10, default 5.",
                ValidLimit, AgentExcerpts.Valid)
            .AddAgentTool<ReadAgentNews, AgentFeedResource, RecentItemsArguments, AgentExcerpts>(
                News, "Read recent saved public News excerpts from the selected feed. Limit 1-10, default 5.",
                ValidLimit, AgentExcerpts.Valid)
            .AddAgentTool<ReadAgentCalendar, AgentCalendarResource, RecentItemsArguments, AgentExcerpts>(
                Calendar, "Read upcoming events from the selected calendar's saved agenda. Limit 1-10, default 5.",
                ValidLimit, AgentExcerpts.Valid);
    }

    private static bool ValidLimit(RecentItemsArguments args) => args.Count is >= 1 and <= RecentItemsArguments.MaxItems;
}
