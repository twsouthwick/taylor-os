using TayOs.Calendar;
using TayOs.Mail;
using TayOs.Services.News;
using TayOs.Services.Weather;
using static TayOs.Today.PaperSourceState;

namespace TayOs.Today;

/// <summary>
/// Builds the edition from the owner's saved sources. Each source is read through the Core contract its module registers,
/// and a section is shown as disabled when that module isn't installed. Weather is the one live read: the forecast
/// provider's latest report for the edition date.
/// </summary>
internal sealed class TodayPaperSource(IServiceProvider services, ITayOsUser user, IJobStateStore jobs,
    TodayPaperFailures failures, TimeProvider clock, ILogger<TodayPaperSource> logger) : ITodayPaperSource
{
    /// <summary>The most Needs you messages the edition carries, as many as Today's Needs you list shows.</summary>
    internal const int MaxMailStories = 6;

    public async Task<TodayPaperEdition> ReadAsync(TimeZoneInfo zone, string? zoneNotice, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var agenda = ReadSectionAsync("Calendar", () => ReadAgendaAsync(now, zone, ct));
        var mail = ReadSectionAsync("Inbox", () => ReadMailAsync(now, ct));
        var digest = ReadSectionAsync("News", () => ReadNewsAsync(now, ct));
        var weather = ReadWeatherAsync(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime), ct);
        await Task.WhenAll(agenda, mail, digest, weather);
        var calendarSection = await agenda;
        var mailSection = await mail;
        var newsSection = await digest;
        PaperStory? lead = (PaperStory?)mailSection.Items.FirstOrDefault(item => item.SavedSummary is not null)
            ?? (PaperStory?)mailSection.Items.FirstOrDefault()
            ?? (PaperStory?)newsSection.Items.FirstOrDefault()
            ?? calendarSection.Items.FirstOrDefault(item => item.Event.End > now)
            ?? calendarSection.Items.FirstOrDefault();
        return new(now, zone, zoneNotice, calendarSection, mailSection, newsSection, lead) { Weather = await weather };
    }

    private async Task<PaperSection<DailyWeather>> ReadWeatherAsync(DateOnly date, CancellationToken ct)
    {
        if (services.GetService<IDailyWeather>() is not { } daily)
            return Section<DailyWeather>(Disabled, "Weather is disabled.");

        try
        {
            return await daily.ReadAsync(date, ct) is { } forecast
                ? new([forecast], [])
                : Section<DailyWeather>(Missing, "No default weather place is saved.");
        }
        catch (Exception ex) when (ex is DailyWeatherUnavailableException || failures.IsUnavailable(ex))
        {
            LogUnavailable("Weather", ex);
            return Section<DailyWeather>(Failed, "The weather forecast could not be loaded.");
        }
    }

    private async Task<PaperSection<PaperAppointment>> ReadAgendaAsync(DateTimeOffset now, TimeZoneInfo zone, CancellationToken ct)
    {
        if (services.GetService<ICalendarAgenda>() is not { } calendars)
            return Section<PaperAppointment>(Disabled, "Calendar is disabled.");

        var accounts = await calendars.ReadAsync(ct);
        var denied = await TodayPaperSources.ReadMissingCalendarAccessAsync(services, ct);
        var notes = denied.Select(account => new PaperSourceNotice(Missing, $"Calendar access is missing for {account.DisplayName}.")).ToList();
        if (accounts.Length == 0 && notes.Count == 0)
            notes.Add(new(Missing, "No calendar accounts are connected."));

        var included = new List<CalendarSnapshot>();
        var origins = new Dictionary<CalendarEvent, PaperCalendarSource>(ReferenceEqualityComparer.Instance);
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
                origins.TryAdd(entry, new(account.Id, calendar.Id, calendar.Name));
        }

        if (included.Count == 0 && accounts.Length > 0 && accounts.All(account => account.Snapshot is not null))
            notes.Add(new(Missing, "No calendars are selected. Choose calendars in Accounts."));

        var day = CalendarAgenda.Create(included, now, zone).Days[0];
        if (included.Any(snapshot => snapshot.From > day.Bounds.Start || snapshot.Until < day.Bounds.End))
            notes.Add(new(Stale, "The saved calendar data does not cover the whole day."));

        return new(day.Events.Select(entry => new PaperAppointment(origins[entry], entry)).ToArray(), notes);
    }

    private async Task<PaperSection<PaperMailStory>> ReadMailAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (services.GetService<ISavedTodayInbox>() is not { } saved)
            return Section<PaperMailStory>(Disabled, "Mail is disabled.");

        var inbox = await saved.ReadNeedsYouAsync(ct);
        var notes = new List<PaperSourceNotice>();
        if (inbox.Mailboxes.Count == 0)
            notes.Add(new(Missing, "No mailboxes are connected."));
        foreach (var mailbox in inbox.Mailboxes)
        {
            if (!mailbox.CanReadMail)
                notes.Add(new(Missing, $"Mail access is missing for {mailbox.DisplayName}."));
            else if (mailbox.Status is InboxSyncStatus.Failed or InboxSyncStatus.Reconnect or InboxSyncStatus.Cancelled)
                notes.Add(new(Failed, $"The latest Inbox sync for {mailbox.DisplayName} did not complete."));
            else if (mailbox.LastSuccessAtUtc is null)
                notes.Add(new(Missing, $"There is no saved Inbox sync for {mailbox.DisplayName}."));
            else if (now - mailbox.LastSuccessAtUtc >= TimeSpan.FromHours(1))
                notes.Add(new(Stale, $"The saved Inbox for {mailbox.DisplayName} may be out of date."));
        }

        var mailboxes = inbox.Mailboxes.Where(mailbox => mailbox.CanReadMail).ToDictionary(mailbox => mailbox.Alias, StringComparer.Ordinal);
        var messages = inbox.NeedsYou.Messages.Where(message => mailboxes.ContainsKey(message.MailboxAlias))
            .Take(MaxMailStories).ToArray();
        var byMailbox = new Dictionary<string, (IMessageLinkFeature? Link, Dictionary<(string, int), BriefingMessage> Summaries)>(StringComparer.Ordinal);
        foreach (var alias in messages.Select(message => message.MailboxAlias).Distinct(StringComparer.Ordinal))
        {
            IMessageLinkFeature? link = null;
            try
            {
                link = (await user.Accounts.GetAsync(alias, ct))?.MessageLink;
            }
            catch (Exception ex) when (failures.IsUnavailable(ex))
            {
                LogUnavailable("original email links", ex);
                notes.Add(new(Failed, $"Original links for {mailboxes[alias].DisplayName} could not be loaded."));
            }
            Dictionary<(string, int), BriefingMessage> summaries = [];
            try
            {
                if (await saved.ReadBriefingAsync(alias, ct) is { } briefing)
                {
                    var selected = messages.Where(message => message.MailboxAlias == alias)
                        .Select(message => (message.MessageId, message.ContentVersion)).ToHashSet();
                    var entries = briefing.Messages.Where(message => message.Section == BriefingSection.NeedsYou
                        && selected.Contains((message.Id, message.ContentVersion))).ToArray();
                    if (entries.Any(message => message.Stale))
                        notes.Add(new(Stale, $"Some saved briefing summaries for {mailboxes[alias].DisplayName} are out of date and not shown."));
                    summaries = entries.Where(message => !message.Stale && !string.IsNullOrWhiteSpace(message.Summary))
                        .ToDictionary(message => (message.Id, message.ContentVersion));
                }
            }
            catch (Exception ex) when (failures.IsUnavailable(ex))
            {
                LogUnavailable("Inbox briefing", ex);
                notes.Add(new(Failed, $"The saved briefing for {mailboxes[alias].DisplayName} could not be read."));
            }
            byMailbox.Add(alias, (link, summaries));
        }
        return new(messages.Select(message =>
        {
            var (link, summaries) = byMailbox[message.MailboxAlias];
            var facts = new PaperMailFacts(message.MailboxAlias, mailboxes[message.MailboxAlias].DisplayName,
                message.MessageId, message.ContentVersion, message.Sender, message.Subject, message.ReceivedAtUtc, link?.WebLink(message.MessageId));
            return new PaperMailStory(facts, summaries.GetValueOrDefault((message.MessageId, message.ContentVersion))?.Summary);
        }).ToArray(), notes);
    }

    private async Task<PaperSection<PaperNewsStory>> ReadNewsAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (services.GetService<INewsGroupedDigestReader>() is not { } reader)
            return Section<PaperNewsStory>(Disabled, "News is disabled.");

        var digest = await reader.ReadLatestAsync(ct);
        var notes = new List<PaperSourceNotice>();
        var terminal = await ReadJobStatusesAsync(NewsJobKinds.DigestNews, "News digest", notes, ct);
        if (LatestUnsuccessful(terminal))
            notes.Add(new(Failed, "The latest News digest did not complete."));
        if (digest is null)
            return new([], [.. notes, new(Missing, "There is no saved News digest.")]);
        if (now - digest.WindowEndUtc >= TimeSpan.FromHours(24))
            notes.Add(new(Stale, "The saved News digest window ended at least a day ago."));

        var ranking = NewsPreferences.Rank(digest, await services.GetRequiredService<INewsPreferenceSettings>().ListAsync(ct));
        var stories = ranking.Developments.Select(item => item.Development)
            .Select(item => new PaperNewsStory(item.Statements.Where(statement => !string.IsNullOrWhiteSpace(statement.Text)).ToArray(),
                item.Sources, item.ConflictingReports))
            .Where(story => story.Statements.Count > 0).Take(5).ToArray();
        return new(stories, notes);
    }

    private async Task<IReadOnlyList<JobSourceStatus>> ReadJobStatusesAsync(JobKind kind, string source,
        List<PaperSourceNotice> notes, CancellationToken ct)
    {
        try
        {
            return await jobs.ReadLatestTerminalStatusesAsync(kind, ct);
        }
        catch (Exception ex) when (failures.IsUnavailable(ex))
        {
            LogUnavailable($"{source} status", ex);
            notes.Add(new(Failed, $"{source} status could not be loaded."));
            return [];
        }
    }

    private async Task<PaperSection<T>> ReadSectionAsync<T>(string source, Func<Task<PaperSection<T>>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (failures.IsUnavailable(ex))
        {
            LogUnavailable(source, ex);
            return Section<T>(Failed, $"Saved {source} data could not be loaded.");
        }
    }

    private void LogUnavailable(string source, Exception ex) =>
        logger.LogWarning("The Today Paper could not read {Source} ({FailureType}).", source, ex.GetType().Name);

    private static bool LatestUnsuccessful(IReadOnlyList<JobSourceStatus> jobs, string? alias = null) =>
        jobs.Any(job => job.ConnectionAlias == alias
            && job.Status is WorkItemStatus.Failed or WorkItemStatus.Reconnect or WorkItemStatus.Cancelled);

    private static PaperSection<T> Section<T>(PaperSourceState state, string text) => new([], [new(state, text)]);
}

internal static class TodayPaperSources
{
    /// <summary>The owner's accounts that could, but don't, grant calendar read access. Empty when the host can't tell.</summary>
    internal static async Task<IReadOnlyList<ConnectedAccountAccessGap>> ReadMissingCalendarAccessAsync(IServiceProvider services,
        CancellationToken ct) => services.GetService<IConnectedAccountAccessGaps>() is { } gaps
        ? await gaps.ReadMissingAsync(ConnectedAccountAccess.CalendarRead, ct)
        : [];
}

/// <summary>Recognizes failures that leave a saved source unavailable, so the edition shows a notice instead of failing.</summary>
internal sealed class TodayPaperFailures(ITransientFailureDetector transient)
{
    public bool IsTransient(Exception ex) => transient.IsTransient(ex);

    public bool IsUnavailable(Exception ex) => ex is InvalidOperationException or PersistenceAccessException
        || transient.IsTransient(ex) || PersistenceAccessException.IsDatabaseAccessFailure(ex);
}

internal static class TodayPaperSourceRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddTodayPaperSource()
        {
            builder.Builder.Services.TryAddSingleton<TodayPaperFailures>();
            builder.Builder.Services.TryAddScoped<ITodayPaperSource, TodayPaperSource>();
            return builder;
        }
    }
}
