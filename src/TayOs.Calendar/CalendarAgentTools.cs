using System.Text.Json;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Calendar;

internal sealed class CalendarAgentScope(ICalendarAgenda agenda, ITayOsUser user, IConnectedAccountRevisions accounts)
    : AgentToolScopeProvider<AgentCalendarResource>
{
    public override string ToolLabel => "Calendar";
    public override string ScopeLabel => "Included calendar";
    public override string Missing => "Connect a calendar in Accounts, then refresh and include it in Calendar.";

    public override async Task<IReadOnlyList<AgentToolScopeOption>> ListAsync(CancellationToken ct)
    {
        var choices = new List<AgentToolScopeOption>();
        foreach (var account in await agenda.ReadAsync(ct))
        {
            if (account.Included?.Calendars is not { Length: > 0 } calendars
                || await accounts.ReadAsync<ICalendarReadFeature>(account.Id, ct) is null)
            {
                continue;
            }
            foreach (var calendar in calendars)
            {
                if (calendar.Id is { Length: > 0 and <= 512 } && !calendar.Id.Any(char.IsControl))
                {
                    choices.Add(new(JsonSerializer.Serialize(new AgentCalendarResource(account.Id, calendar.Id)),
                        $"{account.Name} - {calendar.Name}"));
                }
            }
        }
        return choices;
    }

    public override async Task<AgentToolResourceGrant<AgentCalendarResource>?> ResolveAsync(Guid ownerId, string value, CancellationToken ct)
    {
        if (ownerId != user.Id)
        {
            return null;
        }
        AgentCalendarResource? resource;
        try
        {
            resource = JsonSerializer.Deserialize<AgentCalendarResource>(value);
        }
        catch (JsonException)
        {
            return null;
        }
        return resource is { AccountAlias.Length: > 0, CalendarId.Length: > 0 }
            && await accounts.ReadAsync<ICalendarReadFeature>(resource.AccountAlias, ct) is { } grant
            && await agenda.ReadIncludedCalendarAsync(resource.AccountAlias, resource.CalendarId, ct) is { } selection
                ? new(resource, grant) { SelectionRevision = selection.Revision } : null;
    }

    public override string Describe(AgentCalendarResource resource) => $"Calendar on {resource.AccountAlias}";
}

internal sealed record CalendarItemsArguments(int? Limit = null, string? TimeZoneId = null)
{
    public int GetCount() => new RecentItemsArguments(Limit).GetCount();
    public static bool Valid(CalendarItemsArguments arguments) =>
        RecentItemsArguments.Valid(new(arguments.Limit))
        && (arguments.TimeZoneId is null || arguments.TimeZoneId.Length <= 64 && arguments.Zone() is not null);

    public TimeZoneInfo? Zone() => TimeZoneId is { } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)
        ? zone : null;
}

internal sealed class ReadAgentCalendar(TimeProvider clock, ICalendarAgenda agenda)
    : IAgentToolHandler<AgentCalendarResource, CalendarItemsArguments, AgentExcerpts>
{
    public async Task<AgentExcerpts> ReadAsync(AgentToolContext<AgentCalendarResource> context, CalendarItemsArguments arguments,
        CancellationToken ct) => new([.. (await ReadItemsAsync(context, arguments, ct)).Select(item => item.Excerpt)]);

    internal async Task<AgentReadItem[]> ReadItemsAsync(AgentToolContext<AgentCalendarResource> context,
        CalendarItemsArguments arguments, CancellationToken ct)
    {
        var selected = context.Resource;
        var selection = await agenda.ReadIncludedCalendarAsync(selected.AccountAlias, selected.CalendarId, ct)
            ?? throw new AgentToolAccessException();
        var now = clock.GetUtcNow();
        var zone = context.TimeZone ?? arguments.Zone();
        // Background briefings have no device zone. Keep unresolved events that could still be upcoming,
        // and report the wall time rather than giving those events an invented UTC timestamp.
        var earliestPossibleWallEnd = now.UtcDateTime.AddHours(-14);
        return [.. selection.Calendar.Events.Select(item => zone is null ? item : item.ResolveFloating(zone))
            .Where(item => !item.IsCancelled && (item.IsFloating ? item.End.DateTime > earliestPossibleWallEnd : item.End > now))
            .OrderBy(item => item.IsFloating ? item.Start.DateTime : item.Start.UtcDateTime)
            .ThenBy(item => item.Id, StringComparer.Ordinal).Take(arguments.GetCount())
            .Select(item => new AgentReadItem(item.IsFloating
                ? AgentExcerpts.Item(item.Id, item.Title, null,
                    FormattableString.Invariant($"Local time (floating): {item.Start.DateTime:yyyy-MM-dd HH:mm}"))
                : AgentExcerpts.Item(item.Id, item.Title, item.Start), item.WebLink))];
    }
}

internal static class CalendarAgentTools
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddCalendarAgentTools() =>
            builder.Builder.Services.Any(service => service.ServiceType == typeof(ReadAgentCalendar)) ? builder
            : builder.AddAgentToolScope<AgentCalendarResource, CalendarAgentScope>()
                .AddAgentTool<ReadAgentCalendar, AgentCalendarResource, CalendarItemsArguments, AgentExcerpts>(
                    "tayos.calendar", "Read upcoming events from the selected calendar's saved agenda. Limit 1-10, default 5. If the user's time zone is known, pass its IANA timeZoneId for floating events.",
                    CalendarItemsArguments.Valid, AgentExcerpts.Valid,
                    (reader, context, ct) => reader.ReadItemsAsync(context, new(), ct));
    }
}
