using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes;

/// <summary>A connected calendar account or mailbox that a <see cref="JobKind.SyncCalendar"/> or <see cref="JobKind.SyncInbox"/> job refreshes.</summary>
public sealed record RefreshSource(JobKind Kind, string Alias, string Title)
{
    public static RefreshSource Calendar(CalendarAccount account) => new(JobKind.SyncCalendar, account.Id, $"Refresh calendars: {account.Name}");

    public static RefreshSource Mailbox(PaneInboxMailbox mailbox) => new(JobKind.SyncInbox, mailbox.Alias, $"Refresh Inbox: {mailbox.DisplayName}");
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
    /// Queues a sync for each source that doesn't already have one queued or running, and returns how many were queued.
    /// </summary>
    public static async Task<int> QueueAsync(IAgentOrchestratorService orchestrator, Guid owner, string pane,
        IEnumerable<RefreshSource> sources, IReadOnlyList<WorkItemProgress> jobs, CancellationToken ct)
    {
        var queued = 0;
        foreach (var source in sources.Where(source => !IsActive(jobs, source)))
        {
            await orchestrator.QueueAsync(owner, new TabWorkRequest(Guid.NewGuid().ToString("N"), pane,
                source.Title, Kind: source.Kind, ConnectionAlias: source.Alias), ct);
            queued++;
        }
        return queued;
    }

    public static string Age(TimeSpan age) => age.TotalMinutes < 1 ? "just now"
        : age.TotalDays >= 1 ? $"{(int)age.TotalDays} d ago"
        : age.TotalHours >= 1 ? $"{(int)age.TotalHours} h ago"
        : $"{(int)age.TotalMinutes} min ago";

    public static string Count(int count, string singular, string plural) => $"{count} {(count == 1 ? singular : plural)}";
}
