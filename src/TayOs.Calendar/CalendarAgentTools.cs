using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Calendar;

internal sealed class CalendarAgentScope(ITayOsUser user, Func<IConnectedAccountRevisions> revisions) : ICalendarAgentScope
{
    public async Task<IReadOnlyList<CalendarAgentOption>> ListAsync(CancellationToken ct)
    {
        var choices = new List<CalendarAgentOption>();
        foreach (var account in await user.CalendarAgenda.ReadAsync(ct))
        {
            if (account.Included?.Calendars is not { Length: > 0 } calendars
                || await revisions().ReadAsync<ICalendarReadFeature>(user, account.Id, ct) is null)
            {
                continue;
            }
            foreach (var calendar in calendars)
            {
                if (calendar.Id is { Length: > 0 and <= 512 } && !calendar.Id.Any(char.IsControl))
                {
                    choices.Add(new(account.Id, calendar.Id, $"{account.Name} - {calendar.Name}"));
                }
            }
        }
        return choices;
    }

    public async Task<CalendarAgentGrant?> ResolveAsync(string alias, string calendarId, CancellationToken ct) =>
        alias.Length > 0 && calendarId.Length > 0
        && await revisions().ReadAsync<ICalendarReadFeature>(user, alias, ct) is { } grant
        && await user.CalendarAgenda.ReadIncludedCalendarAsync(alias, calendarId, ct) is { } selection
            ? new(grant, selection.Revision) : null;
}

internal sealed class CalendarAgentToolScope(Guid owner, ICalendarAgentScope scope)
    : AgentToolScopeProvider<AgentCalendarResource>
{
    public override string ToolLabel => "Calendar";
    public override string ScopeLabel => "Included calendar";
    public override string Missing => "Connect a calendar in Accounts, then refresh and include it in Calendar.";

    public override async Task<IReadOnlyList<AgentToolScopeOption>> ListAsync(CancellationToken ct) =>
        [.. (await scope.ListAsync(ct)).Select(option =>
            new AgentToolScopeOption(JsonSerializer.Serialize(new AgentCalendarResource(option.Alias, option.CalendarId)), option.Label))];

    public override async Task<AgentToolResourceGrant<AgentCalendarResource>?> ResolveAsync(Guid ownerId, string value, CancellationToken ct)
    {
        if (ownerId != owner)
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
            && await scope.ResolveAsync(resource.AccountAlias, resource.CalendarId, ct) is { } grant
                ? new(resource, grant.Revision) { SelectionRevision = grant.SelectionRevision } : null;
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
        internal ITayOsBuilder AddCalendarAgentTools()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(ReadAgentCalendar)))
                return builder;

            // Agents still discovers scope metadata and dispatches through this keyed SDK registration.
            services.TryAddKeyedScoped<AgentToolScopeProvider>(typeof(AgentCalendarResource), (provider, _) =>
            {
                var user = provider.GetRequiredService<ITayOsUser>();
                return new CalendarAgentToolScope(user.Id, user.CalendarAgentScope);
            });
            return builder.AddAgentTool<ReadAgentCalendar, AgentCalendarResource, CalendarItemsArguments, AgentExcerpts>(
                "tayos.calendar", "Read upcoming events from the selected calendar's saved agenda. Limit 1-10, default 5. If the user's time zone is known, pass its IANA timeZoneId for floating events.",
                CalendarItemsArguments.Valid, AgentExcerpts.Valid,
                (reader, context, ct) => reader.ReadItemsAsync(context, new(), ct));
        }
    }
}
