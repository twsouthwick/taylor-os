using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// Loads the owner's saved calendars and Inbox for Today, queues due background calendar refreshes and runs the
/// pane's actions. Marking mail handled changes only Taylor OS state; the mailbox isn't changed.
/// </summary>
public sealed class TodayPaneState(ICalendarPaneSource calendars, ITodayPaneInbox inbox, IAgentOrchestratorService orchestrator,
    IPaneFailures failures, TimeProvider clock, ILogger logger, Task<AuthenticationState> authentication) : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<string> _autoRefreshed = [];
    private int _calendarLoadVersion;
    private int _inboxLoadVersion;

    public CalendarAccount[]? Accounts { get; private set; }

    public PaneInboxToday? Inbox { get; private set; }

    public string? CalendarError { get; private set; }

    public string? InboxError { get; private set; }

    /// <summary>The outcome of the last action, or a time zone notice.</summary>
    public string? Notice { get; private set; }

    public bool Working { get; private set; }

    public TodayTime Time { get; private set; } = new(null);

    public CancellationToken Lifetime => _lifetime.Token;

    public void SetZone(TimeZoneInfo zone, string? notice)
    {
        Time = new(zone);
        if (notice is not null)
        {
            Notice = notice;
        }
    }

    public async Task LoadAsync(IReadOnlyList<WorkItemProgress> jobs, Func<Task> jobsChanged)
    {
        var owner = await OwnerIdentity.RequireOwnerAsync(authentication);
        await Task.WhenAll(LoadCalendarsAsync(owner, jobs, jobsChanged), LoadInboxAsync(owner));
    }

    /// <summary>The seven-day agenda of included calendars, once the time zone is known.</summary>
    public CalendarAgenda? CreateAgenda() => Accounts is { Length: > 0 } accounts && Time.Zone is { } zone
        ? CalendarAgenda.Create(accounts.Select(account => account.Included), clock.GetUtcNow(), zone)
        : null;

    /// <summary>Why there's no agenda to show, or null when there is one.</summary>
    public string? AgendaPlaceholder(IReadOnlyList<WorkItemProgress> jobs) => Accounts switch
    {
        null => CalendarError is null ? "Loading calendars…" : "Calendars couldn't be loaded.",
        { Length: 0 } => "Connect an account with calendar access in Accounts to see your agenda.",
        _ when Time.Zone is null => "Waiting for your device's time zone.",
        var accounts when accounts.All(account => account.Snapshot is null) =>
            accounts.Select(account => MissingAgendaStatus(account, jobs)).FirstOrDefault(status => status is not null)
                ?? "Refresh calendars in Sources to see your agenda.",
        _ => null,
    };

    public DateOnly? Today => Time.Zone is { } zone ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime) : null;

    public static WorkItemProgress? LatestSync(IReadOnlyList<WorkItemProgress> jobs, JobKind kind, string account) => jobs
        .Where(item => item.Kind == kind && item.ConnectionAlias == account)
        .OrderBy(item => item.IsTerminal).ThenByDescending(item => item.UpdatedAt).FirstOrDefault();

    /// <summary>Why a synced account has no agenda to show, or null when it has one or was never synced.</summary>
    public static string? MissingAgendaStatus(CalendarAccount account, IReadOnlyList<WorkItemProgress> jobs) =>
        account.Snapshot is not null || account.SyncedAt is null ? null
            : LatestSync(jobs, JobKind.SyncCalendar, account.Id) switch
            {
                { Status: WorkItemStatus.Reconnect } => "Reconnect this account in Accounts to see its agenda.",
                { IsTerminal: true, Status: not WorkItemStatus.Completed } => "The agenda couldn't be refreshed. Refresh calendars to try again.",
                _ => "Refreshing…",
            };

    public Task QueueRefreshAsync(JobKind kind, string account, string title, Func<Task> jobsChanged) => RunAsync(async (owner, ct) =>
    {
        var job = await orchestrator.QueueAsync(owner, new TabWorkRequest(Guid.NewGuid().ToString("N"), "Today",
            title, Kind: kind, ConnectionAlias: account), ct);
        await jobsChanged();
        return $"{job.Title}: {job.StatusLabel}.";
    });

    public Task MarkHandledAsync(PaneInboxMessage message) => RunAsync(async (owner, ct) =>
    {
        var changed = await inbox.SetHandledAsync(owner, message.MailboxAlias, message.MessageId, true, ct);
        if (Inbox is { } current)
        {
            _inboxLoadVersion++;
            var remaining = current.NeedsYou.Messages.Where(item =>
                (item.MailboxAlias, item.MessageId) != (message.MailboxAlias, message.MessageId)).ToArray();
            var removed = current.NeedsYou.Messages.Count - remaining.Length;
            Inbox = current with { NeedsYou = current.NeedsYou with
            {
                Messages = remaining,
                Total = Math.Max(0, current.NeedsYou.Total - removed)
            } };
        }
        await LoadInboxAsync(owner);
        return changed ? "Marked handled in Taylor OS. Your mailbox was not changed." : "That message is no longer in the saved Inbox.";
    });

    public Task SetIncludedAsync(string account, string calendar, bool included) => RunAsync(async (owner, ct) =>
    {
        var changed = await calendars.SetIncludedAsync(owner, account, calendar, included, ct);
        if (changed && Accounts?.SingleOrDefault(value => value.Id == account) is { } current)
        {
            // Ignore earlier in-flight reads that may still contain the previous setting.
            _calendarLoadVersion++;
            if (included) current.Excluded.Remove(calendar);
            else current.Excluded.Add(calendar);
        }
        return changed ? "Calendar inclusion updated." : "This calendar is no longer available.";
    });

    private async Task LoadCalendarsAsync(Guid owner, IReadOnlyList<WorkItemProgress> jobs, Func<Task> jobsChanged)
    {
        var version = ++_calendarLoadVersion;
        try
        {
            var accounts = await calendars.ReadAsync(owner, _lifetime.Token);
            if (version == _calendarLoadVersion)
            {
                Accounts = accounts;
                CalendarError = null;
                await QueueDueRefreshesAsync(owner, accounts, jobs, jobsChanged);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (failures.IsTransient(ex))
        {
            logger.LogWarning(ex, "Could not load saved calendars.");
            if (version == _calendarLoadVersion)
            {
                CalendarError = "Calendar data is temporarily unavailable. Previously loaded data, if any, is shown.";
            }
        }
    }

    private async Task LoadInboxAsync(Guid owner)
    {
        var version = ++_inboxLoadVersion;
        try
        {
            var today = await inbox.GetTodayAsync(owner, _lifetime.Token);
            if (version == _inboxLoadVersion)
            {
                Inbox = today;
                InboxError = null;
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (failures.IsTransient(ex))
        {
            logger.LogWarning(ex, "Could not load saved Inbox data for Today.");
            if (version == _inboxLoadVersion)
            {
                InboxError = "Inbox data is temporarily unavailable. Previously loaded mail, if any, is shown.";
            }
        }
    }

    // The agenda lives only in the shared cache. After a miss (expired, evicted or Redis restarted) or once it is
    // due, queue a background refresh with the source's refresh key. The key is shared across tabs and changes
    // each refresh interval, so each tab queues at most once per interval and the queue coalesces the rest.
    // Accounts that were never synced, or whose last refresh needs a reconnect, are skipped.
    private async Task QueueDueRefreshesAsync(Guid owner, CalendarAccount[] accounts, IReadOnlyList<WorkItemProgress> jobs, Func<Task> jobsChanged)
    {
        var queued = false;
        foreach (var account in accounts)
        {
            if (account.RefreshKey is not { } key
                || LatestSync(jobs, JobKind.SyncCalendar, account.Id) is { IsTerminal: false } or { Status: WorkItemStatus.Reconnect }
                || !_autoRefreshed.Add(key))
            {
                continue;
            }
            try
            {
                await orchestrator.QueueAsync(owner, new TabWorkRequest(key, "Today",
                    $"Refresh calendars: {account.Name}", Kind: JobKind.SyncCalendar, ConnectionAlias: account.Id), _lifetime.Token);
                queued = true;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is InvalidOperationException || failures.IsTransient(ex))
            {
                _autoRefreshed.Remove(key);
                logger.LogWarning(ex, "Could not queue a background calendar refresh.");
            }
        }
        if (queued)
        {
            await jobsChanged();
        }
    }

    private async Task RunAsync(Func<Guid, CancellationToken, Task<string>> action)
    {
        if (Working) return;
        Working = true;
        try
        {
            Notice = await action(await OwnerIdentity.RequireOwnerAsync(authentication), _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is InvalidOperationException || failures.IsTransient(ex))
        {
            logger.LogWarning(ex, "Could not confirm the Today action.");
            Notice = "The action could not be confirmed. Check Today or Workstreams before trying again.";
        }
        finally
        {
            Working = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        _lifetime.Dispose();
    }
}