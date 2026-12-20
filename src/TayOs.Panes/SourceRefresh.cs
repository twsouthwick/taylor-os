using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes;

/// <summary>A connected calendar account or mailbox that a <see cref="CalendarJobKinds.SyncCalendar"/> or <see cref="MailJobKinds.SyncInbox"/> job refreshes.</summary>
public sealed record RefreshSource(JobKind Kind, string Alias, string Name)
{
    public string Title => Kind == CalendarJobKinds.SyncCalendar ? $"Refresh calendars: {Name}" : $"Refresh Inbox: {Name}";

    public static RefreshSource Calendar(CalendarAccount account) => new(CalendarJobKinds.SyncCalendar, account.Id, account.Name);

    public static RefreshSource Mailbox(PaneInboxMailbox mailbox) => new(MailJobKinds.SyncInbox, mailbox.Alias, mailbox.DisplayName);
}

/// <summary>Queues and tracks the existing calendar and Inbox sync jobs for panes that offer a refresh.</summary>
public static class SourceRefresh
{
    /// <summary>The source's active sync job if there is one, otherwise its most recently updated one.</summary>
    public static WorkItemProgress? LatestSync(IReadOnlyList<WorkItemProgress> jobs, JobKind kind, string alias) => jobs
        .Where(item => item.Kind == kind && item.ConnectionAlias == alias)
        .OrderBy(item => item.IsTerminal).ThenByDescending(item => item.UpdatedAt).FirstOrDefault();

    /// <summary>Whether a sync for the source is queued or running.</summary>
    public static bool IsActive(IReadOnlyList<WorkItemProgress> jobs, RefreshSource source) =>
        LatestSync(jobs, source.Kind, source.Alias) is { IsTerminal: false };

    /// <summary>How many of the sources have a sync queued or running.</summary>
    public static int ActiveCount(IReadOnlyList<WorkItemProgress> jobs, IEnumerable<RefreshSource> sources) =>
        sources.Count(source => IsActive(jobs, source));

    /// <summary>
    /// Queues a sync for each source that doesn't already have one queued or running. A source that can't be queued,
    /// such as one disconnected since it loaded, is reported in <see cref="RefreshResult.Failed"/> and the rest still queue.
    /// </summary>
    public static async Task<RefreshResult> QueueAsync(IAgentOrchestratorService orchestrator, IPaneFailures failures,
        string pane, IEnumerable<RefreshSource> sources, IReadOnlyList<WorkItemProgress> jobs, CancellationToken ct)
    {
        var queued = 0;
        List<(RefreshSource, Exception)> failed = [];
        foreach (var source in sources.Where(source => !IsActive(jobs, source)))
        {
            try
            {
                await orchestrator.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), pane,
                    source.Title, Kind: source.Kind, ConnectionAlias: source.Alias), ct);
                queued++;
            }
            catch (Exception ex) when (ex is InvalidOperationException || failures.IsTransient(ex))
            {
                failed.Add((source, ex));
            }
        }
        return new(queued, failed);
    }

    public static string Age(TimeSpan age) => age.TotalMinutes < 1 ? "just now"
        : age.TotalDays >= 1 ? $"{(int)age.TotalDays} d ago"
        : age.TotalHours >= 1 ? $"{(int)age.TotalHours} h ago"
        : $"{(int)age.TotalMinutes} min ago";

    public static string Count(int count, string singular, string plural) => $"{count} {(count == 1 ? singular : plural)}";
}

/// <summary>How many sources a refresh queued, and the sources it couldn't queue with why.</summary>
public sealed record RefreshResult(int Queued, IReadOnlyList<(RefreshSource Source, Exception Error)> Failed);
