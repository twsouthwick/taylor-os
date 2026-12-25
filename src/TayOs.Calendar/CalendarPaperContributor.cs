using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Ai;
using TayOs.Data;
using TayOs.Models;
using TayOs.Papers;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Today;
using static TayOs.Today.PaperSourceState;

namespace TayOs.Calendar;

internal sealed class CalendarPaperContributor(ICalendarAgenda calendars, IServiceProvider services, IJobStateStore jobs,
    IEnumerable<AccountProviderDefinition> providers, ITransientFailureDetector transient,
    ILogger<CalendarPaperContributor> logger) : ITodayPaperContributor
{
    public PaperSectionDescriptor Section => new("agenda", "Calendar", 10, PaperSectionPresentation.Schedule, KeepAll: true,
        Display: new("Today at a glance", "On the calendar", "Calendar", "No events today on your selected calendars.",
            PaneId: "calendar", LinkLabel: "Open Calendar"));

    public string EditorialInstructions =>
        "Recommend deskEdition when the day's calendar dominates. Today's calendar is always shown in the schedule.";

    public int? LeadRank(PaperStory story, PaperReadContext context) =>
        ((PaperAppointment)story).Event.End > context.Now ? 3 : 4;

    public IEnumerable<PaperCandidate> Candidates(PaperSection<PaperStory> section, PaperReadContext context) =>
        section.Items.OfType<PaperAppointment>().Where(item => !item.Event.IsCancelled).Take(20)
            .Select((item, i) => new PaperCandidate($"e{i + 1}", item, JsonSerializer.SerializeToElement(new
            {
                kind = "calendar",
                title = AiJobReplies.Clean(item.Event.Title, 200),
                when = EventTime(item.Event, context.Zone, context.Date),
                calendar = AiJobReplies.Clean(item.Source.CalendarName, 80),
                location = item.Event.Location is { } location ? AiJobReplies.Clean(location, 120) : null
            })));

    public async Task<bool> HasAccessAsync(IReadOnlyList<PaperStory> stories, CancellationToken ct)
    {
        var aliases = stories.Cast<PaperAppointment>().Select(item => item.Source.AccountAlias).ToHashSet(StringComparer.Ordinal);
        var denied = (await ReadMissingCalendarAccessAsync(ct)).Select(gap => gap.Alias);
        return aliases.IsSubsetOf(await ReadProviderBackedAliasesAsync(ct)) && !aliases.Overlaps(denied);
    }

    public async Task<PaperSection<PaperStory>> ReadAsync(PaperReadContext context, CancellationToken ct)
    {
        var (now, zone) = context;

        // Saved editions can outlive local capabilities. Require a registered provider-backed account.
        var eligible = (await ReadProviderBackedAliasesAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var accounts = (await calendars.ReadAsync(ct)).Where(account => eligible.Contains(account.Id)).ToArray();
        var denied = await ReadMissingCalendarAccessAsync(ct);
        var notes = denied.Select(account => new PaperSourceNotice(Missing, $"Calendar access is missing for {account.DisplayName}.")).ToList();
        if (accounts.Length == 0 && notes.Count == 0)
            notes.Add(new(Missing, "No calendar accounts are connected."));

        var included = new List<CalendarSnapshot>();
        var origins = new Dictionary<CalendarEvent, PaperCalendarSource>();
        var terminal = accounts.Length > 0 ? await ReadJobStatusesAsync(CalendarJobKinds.SyncCalendar, "Calendar sync", notes, ct) : [];
        foreach (var account in accounts)
        {
            var snapshot = account.Included;
            if (snapshot is { Calendars.Length: 0 })
                continue;

            if (LatestUnsuccessful(terminal, account.Id))
                notes.Add(new(Failed, $"The latest calendar sync for {account.Name} did not complete."));
            if (snapshot is null)
            {
                notes.Add(new(Missing, $"No saved agenda is available for {account.Name}."));
                continue;
            }
            if (account.RefreshKey is not null || now - account.SyncedAt >= TimeSpan.FromMinutes(15))
                notes.Add(new(Stale, $"The saved agenda for {account.Name} may be out of date."));

            included.Add(snapshot);
            foreach (var calendar in snapshot.Calendars)
            foreach (var entry in calendar.Events)
                origins.TryAdd(entry.ResolveFloating(zone), new(account.Id, calendar.Id, calendar.Name));
        }

        if (included.Count == 0 && accounts.Length > 0 && accounts.All(account => account.Snapshot is not null))
            notes.Add(new(Missing, "No calendars are selected. Choose calendars in Accounts."));

        var day = TayOs.Services.CalendarAgenda.Create(included, now, zone).Days[0];
        if (included.Any(snapshot => snapshot.From > day.Bounds.Start || snapshot.Until < day.Bounds.End))
            notes.Add(new(Stale, "The saved calendar data does not cover the whole day."));

        return new(day.Events.Select(entry => (PaperStory)new PaperAppointment(origins[entry], entry)).ToArray(), notes);
    }

    private Task<string[]> ReadProviderBackedAliasesAsync(CancellationToken ct) =>
        UserCalendarStores.Of(services.GetRequiredService<ITayOsUser>()).Store
            .ReadProviderBackedAliasesAsync(providers.Select(provider => provider.Kind.Id).ToArray(), ct);

    /// <summary>The owner's accounts that could, but don't, grant calendar read access. Empty when the host can't tell.</summary>
    private async Task<IReadOnlyList<ConnectedAccountAccessGap>> ReadMissingCalendarAccessAsync(CancellationToken ct) => services.GetService<IConnectedAccountAccessGaps>() is { } gaps
        ? await gaps.ReadMissingAsync(ConnectedAccountAccess.CalendarRead, ct)
        : [];

    /// <summary>The event's time on <paramref name="date"/>, with dates for the ends that fall on other days.</summary>
    private static string EventTime(CalendarEvent entry, TimeZoneInfo zone, DateOnly date)
    {
        if (entry.AllDayStart is not null || entry.HasUnknownAllDayDates) return "All day";
        var start = TimeZoneInfo.ConvertTime(entry.Start, zone);
        var end = TimeZoneInfo.ConvertTime(entry.End, zone);
        return $"{(DateOnly.FromDateTime(start.DateTime) == date ? start.ToString("t") : start.ToString("g"))}–"
            + (DateOnly.FromDateTime(end.DateTime) == date ? end.ToString("t") : end.ToString("g"));
    }

    private async Task<IReadOnlyList<JobSourceStatus>> ReadJobStatusesAsync(JobKind kind, string source,
        List<PaperSourceNotice> notes, CancellationToken ct)
    {
        try
        {
            return await jobs.ReadLatestTerminalStatusesAsync(kind, ct);
        }
        catch (Exception ex) when (PaperReadFailures.IsUnavailable(transient, ex))
        {
            LogUnavailable($"{source} status", ex);
            notes.Add(new(Failed, $"{source} status could not be loaded."));
            return [];
        }
    }

    private void LogUnavailable(string source, Exception ex) =>
        logger.LogWarning("The Today Paper could not read {Source} ({FailureType}).", source, ex.GetType().Name);

    private static bool LatestUnsuccessful(IReadOnlyList<JobSourceStatus> jobs, string? alias = null) =>
        jobs.Any(job => job.ConnectionAlias == alias
            && job.Status is WorkItemStatus.Failed or WorkItemStatus.Reconnect or WorkItemStatus.Cancelled);
}
