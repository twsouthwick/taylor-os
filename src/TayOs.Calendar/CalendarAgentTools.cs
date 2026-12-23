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

internal sealed class ReadAgentCalendar(TimeProvider clock, ICalendarAgenda agenda)
    : IAgentToolHandler<AgentCalendarResource, RecentItemsArguments, AgentExcerpts>
{
    public async Task<AgentExcerpts> ReadAsync(AgentToolContext<AgentCalendarResource> context, RecentItemsArguments arguments,
        CancellationToken ct) => new([.. (await ReadItemsAsync(context.Resource, arguments, ct)).Select(item => item.Excerpt)]);

    internal async Task<AgentReadItem[]> ReadItemsAsync(AgentCalendarResource selected, RecentItemsArguments arguments, CancellationToken ct)
    {
        var selection = await agenda.ReadIncludedCalendarAsync(selected.AccountAlias, selected.CalendarId, ct)
            ?? throw new AgentToolAccessException();
        var now = clock.GetUtcNow();
        // Adapters preserve shifted end instants and represent date-only bounds as exclusive UTC midnights.
        return [.. selection.Calendar.Events.Where(item => !item.IsCancelled && item.End > now)
            .OrderBy(item => item.Start).ThenBy(item => item.Id, StringComparer.Ordinal).Take(arguments.GetCount())
            .Select(item => new AgentReadItem(AgentExcerpts.Item(item.Id, item.Title, item.Start), item.WebLink))];
    }
}

internal static class CalendarAgentTools
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddCalendarAgentTools() =>
            builder.Builder.Services.Any(service => service.ServiceType == typeof(ReadAgentCalendar)) ? builder
            : builder.AddAgentToolScope<AgentCalendarResource, CalendarAgentScope>()
                .AddAgentTool<ReadAgentCalendar, AgentCalendarResource, RecentItemsArguments, AgentExcerpts>(
                    "tayos.calendar", "Read upcoming events from the selected calendar's saved agenda. Limit 1-10, default 5.",
                    RecentItemsArguments.Valid, AgentExcerpts.Valid,
                    (reader, context, ct) => reader.ReadItemsAsync(context.Resource, new(), ct));
    }
}
