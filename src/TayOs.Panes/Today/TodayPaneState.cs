using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// Loads the owner's saved calendars and Inbox for Today, queues due background calendar refreshes and runs the
/// pane's actions. Inbox dispositions change only Taylor OS state.
/// </summary>
public sealed class TodayPaneState(ICalendarPaneSource? calendars, ITodayPaneInbox? inbox, IAgentOrchestratorService orchestrator,
    IPaneFailures failures, TimeProvider clock, ILogger logger, Task<AuthenticationState> authentication) : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<string> _autoRefreshed = [];
    private int _calendarLoadVersion;
    private int _inboxLoadVersion;
    private (string Alias, string Id)? _pendingDismissal;
    private (PaneInboxDismissal Action, Func<CancellationToken, Task<bool>> Apply)? _undo;

    public CalendarAccount[]? Accounts { get; private set; }

    /// <summary>Whether the owner has a calendar account or mailbox, including one that's syncing or needs repair.</summary>
    public bool HasSources => HasCalendars || Inbox is { Mailboxes.Count: > 0 };

    public bool HasCalendars => Accounts is { Length: > 0 };
    public IReadOnlyList<PaneAccessGap> MissingCalendarAccess { get; private set; } = [];

    public PaneInboxToday? Inbox { get; private set; }

    public PaneInboxToday? DisplayedInbox => Inbox is { } inbox && _pendingDismissal is { } pending ? Without(inbox, pending) : Inbox;

    public string? CalendarError { get; private set; }

    public string? InboxError { get; private set; }

    public string? Notice { get; private set; }
    public string? ZoneNotice { get; private set; }
    public string? DismissalError { get; private set; }
    public string? UndoLabel => _undo is { } undo ? undo.Action == PaneInboxDismissal.Handled ? "Marked handled." : "Marked not for me." : null;

    public bool Working { get; private set; }

    public TodayTime Time { get; private set; } = new(null);

    public CancellationToken Lifetime => _lifetime.Token;

    public void SetZone(TimeZoneInfo zone, string? notice)
    {
        Time = new(zone);
        ZoneNotice = notice;
    }

    public void DismissZoneNotice() => ZoneNotice = null;

    public DateTimeOffset Now => clock.GetUtcNow();

    public async Task LoadAsync(IReadOnlyList<WorkItemProgress> jobs, Func<Task> jobsChanged)
    {
        if (calendars is null && inbox is null) return;
        await OwnerIdentity.RequireOwnerAsync(authentication);
        await Task.WhenAll(LoadCalendarsCoreAsync(jobs, jobsChanged), LoadInboxAsync());
    }

    /// <summary>Reloads the saved calendars after they change, queueing any refresh that's now due.</summary>
    public async Task LoadCalendarsAsync(IReadOnlyList<WorkItemProgress> jobs, Func<Task> jobsChanged)
    {
        await OwnerIdentity.RequireOwnerAsync(authentication);
        await LoadCalendarsCoreAsync(jobs, jobsChanged);
    }

    /// <summary>The seven-day agenda of included calendars, once the time zone is known.</summary>
    public CalendarAgenda? CreateAgenda(DateTimeOffset now) => Accounts is { Length: > 0 } accounts && Time.Zone is { } zone
        && accounts.Any(account => account.Snapshot is not null) && !NoCalendarsSelected
        ? CalendarAgenda.Create(accounts.Select(account => account.Included), now, zone)
        : null;

    /// <summary>Whether the owner has saved calendars but selected none of them in Accounts.</summary>
    public bool NoCalendarsSelected => Accounts is { } accounts
        && accounts.Any(account => account.Snapshot is { Calendars.Length: > 0 })
        && accounts.All(account => account.Snapshot is null || account.Snapshot.Calendars.All(calendar => account.Excluded.Contains(calendar.Id)));

    /// <summary>Why there's no agenda to show, or null when there is one.</summary>
    public string? AgendaPlaceholder(IReadOnlyList<WorkItemProgress> jobs) => Accounts switch
    {
        null => null,
        // Without a calendar account, the agenda shows only its access gaps or errors.
        { Length: 0 } => null,
        _ when Time.Zone is null => "Waiting for your device's time zone.",
        var accounts when accounts.All(account => account.Snapshot is null) =>
            accounts.Select(account => MissingAgendaStatus(account, jobs)).FirstOrDefault(status => status is not null)
                ?? "Choose Refresh to see your agenda.",
        _ when NoCalendarsSelected => "No calendars are selected. Choose the calendars to show in Accounts.",
        _ => null,
    };

    public DateOnly? Today => Time.Zone is { } zone ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime) : null;

    public string? CalendarWarning(IReadOnlyList<WorkItemProgress> jobs) => CalendarError
        ?? (CalendarSyncFailed(jobs) ? "A calendar refresh failed. See Sources for details." : null);

    public (string Label, bool Warning) Freshness(IReadOnlyList<WorkItemProgress> jobs)
    {
        var now = Now;
        var accounts = Accounts ?? [];
        var mailboxes = Inbox?.Mailboxes.Where(mailbox => mailbox.CanReadMail).ToArray() ?? [];
        var stamps = accounts.Select(a => a.SyncedAt).Concat(mailboxes.Select(m => m.LastSuccessAtUtc)).ToArray();
        var warning = CalendarWarning(jobs) is not null || InboxError is not null
            || accounts.Any(a => a.Snapshot is null || a.RefreshKey is not null || now - a.SyncedAt >= TimeSpan.FromMinutes(15))
            || mailboxes.Any(m => m.SyncFailed || m.LastError is not null || now - m.LastSuccessAtUtc >= TimeSpan.FromHours(1))
            || stamps.Contains(null);
        var oldest = stamps.OfType<DateTimeOffset>().Order().Select(stamp => (DateTimeOffset?)stamp).FirstOrDefault();
        var loading = calendars is not null && Accounts is null || inbox is not null && Inbox is null;
        var label = oldest is { } synced ? $"Synced {TodayTime.Age(now - synced)}"
            : warning ? "Not synced" : loading ? "Checking sync…" : "Sources";
        return (label, warning);
    }

    private bool CalendarSyncFailed(IReadOnlyList<WorkItemProgress> jobs) => Accounts?.Any(a =>
        LatestSync(jobs, CalendarJobKinds.SyncCalendar, a.Id) is { Status: WorkItemStatus.Failed or WorkItemStatus.Cancelled or WorkItemStatus.Reconnect }) == true;

    public static WorkItemProgress? LatestSync(IReadOnlyList<WorkItemProgress> jobs, JobKind kind, string account) =>
        SourceRefresh.LatestSync(jobs, kind, account);

    /// <summary>Every loaded calendar account and readable mailbox shown in Sources.</summary>
    public IReadOnlyList<RefreshSource> RefreshSources =>
        [.. (Accounts ?? []).Select(RefreshSource.Calendar),
            .. (Inbox?.Mailboxes ?? []).Where(mailbox => mailbox.CanReadMail).Select(RefreshSource.Mailbox)];

    /// <summary>Whether Refresh can run: sources are loaded, no action is in progress and none is already refreshing.</summary>
    public bool CanRefreshAll(IReadOnlyList<WorkItemProgress> jobs) =>
        !Working && RefreshSources is { Count: > 0 } sources && SourceRefresh.ActiveCount(jobs, sources) == 0;

    /// <summary>Queues the existing calendar and Inbox syncs for every source without one already queued or running.</summary>
    public Task RefreshAllAsync(IReadOnlyList<WorkItemProgress> jobs, Func<Task> jobsChanged) => RunAsync(async (owner, ct) =>
    {
        var result = await SourceRefresh.QueueAsync(orchestrator, failures, "Today", RefreshSources, jobs, ct);
        foreach (var (source, error) in result.Failed)
        {
            logger.LogWarning(error, "Could not queue a {Kind} refresh.", source.Kind);
        }
        if (result.Queued > 0) await jobsChanged();
        var failed = result.Failed.Count == 0 ? ""
            : $" {SourceRefresh.Count(result.Failed.Count, "source", "sources")} couldn't be refreshed. Check Accounts, then try again.";
        return result switch
        {
            { Queued: 0, Failed.Count: 0 } => "Every source is already refreshing.",
            { Queued: 0 } => failed.TrimStart(),
            _ => $"Refreshing {SourceRefresh.Count(result.Queued, "source", "sources")}.{failed}",
        };
    });

    /// <summary>Why a synced account has no agenda to show, or null when it has one or was never synced.</summary>
    public static string? MissingAgendaStatus(CalendarAccount account, IReadOnlyList<WorkItemProgress> jobs) =>
        account.Snapshot is not null || account.SyncedAt is null ? null
            : LatestSync(jobs, CalendarJobKinds.SyncCalendar, account.Id) switch
            {
                { Status: WorkItemStatus.Reconnect } => "Reconnect this account in Accounts to see its agenda.",
                { IsTerminal: true, Status: not WorkItemStatus.Completed } => "The agenda couldn't be refreshed. Refresh calendars to try again.",
                _ => "Refreshing…",
            };

    public Task QueueRefreshAsync(JobKind kind, string account, string title, Func<Task> jobsChanged) => RunAsync(async (owner, ct) =>
    {
        var job = await orchestrator.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "Today",
            title, Kind: kind, ConnectionAlias: account), ct);
        await jobsChanged();
        return $"{job.Title}: {job.StatusLabel}.";
    });

    public Task DismissMessageAsync((PaneInboxMessage Message, PaneInboxDismissal Action) change) => RunDismissalAsync(async ct =>
    {
        var (message, action) = change;
        var key = (message.MailboxAlias, message.MessageId);
        _pendingDismissal = key;
        var store = inbox ?? throw new InvalidOperationException("Inbox is disabled.");
        var undo = await store.DismissAsync(message, action, ct);
        if (undo is not null)
        {
            _undo = (action, undo);
            if (Inbox is { } current) Inbox = Without(current, key);
        }
        else
        {
            DismissalError = "That message changed or is no longer in Needs you.";
        }
        await LoadInboxAsync();
    });

    public Task UndoDismissalAsync() => RunDismissalAsync(async ct =>
    {
        if (_undo is not { } undo) return;
        if (!await undo.Apply(ct))
        {
            DismissalError = "That message changed; there is nothing to undo.";
        }
        _undo = null;
        await LoadInboxAsync();
    });

    private static PaneInboxToday Without(PaneInboxToday current, (string Alias, string Id) key)
    {
        var page = current.NeedsYou;
        var remaining = page.Messages.Where(item => (item.MailboxAlias, item.MessageId) != key).ToArray();
        return current with { NeedsYou = page with { Messages = remaining, Total = page.Total - (page.Messages.Count - remaining.Length) } };
    }

    private async Task RunDismissalAsync(Func<CancellationToken, Task> action)
    {
        if (Working) return;
        Working = true;
        DismissalError = null;
        try
        {
            await action(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is InvalidOperationException || failures.IsTransient(ex))
        {
            logger.LogWarning(ex, "Could not confirm the saved Inbox action.");
            DismissalError = "The change could not be confirmed. Reloading the saved Inbox.";
            await LoadInboxAsync();
        }
        finally
        {
            _pendingDismissal = null;
            Working = false;
        }
    }

    private async Task LoadCalendarsCoreAsync(IReadOnlyList<WorkItemProgress> jobs, Func<Task> jobsChanged)
    {
        if (calendars is null) return;
        var version = ++_calendarLoadVersion;
        try
        {
            var accounts = await calendars.ReadAsync(_lifetime.Token);
            var missingAccess = await calendars.ReadMissingReadAccessAsync(_lifetime.Token);
            if (version == _calendarLoadVersion)
            {
                Accounts = accounts;
                MissingCalendarAccess = missingAccess;
                CalendarError = null;
                await QueueDueRefreshesAsync(accounts, jobs, jobsChanged);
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

    /// <summary>Reloads the saved Inbox after it changes.</summary>
    public async Task LoadInboxAsync()
    {
        if (inbox is null) return;
        var version = ++_inboxLoadVersion;
        try
        {
            var today = await inbox.GetTodayAsync(_lifetime.Token);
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
    private async Task QueueDueRefreshesAsync(CalendarAccount[] accounts, IReadOnlyList<WorkItemProgress> jobs, Func<Task> jobsChanged)
    {
        var queued = false;
        foreach (var account in accounts)
        {
            if (account.RefreshKey is not { } key
                || LatestSync(jobs, CalendarJobKinds.SyncCalendar, account.Id) is { IsTerminal: false } or { Status: WorkItemStatus.Reconnect }
                || !_autoRefreshed.Add(key))
            {
                continue;
            }
            try
            {
                await orchestrator.QueueAsync(new TabWorkRequest(key, "Today",
                    $"Refresh calendars: {account.Name}", Kind: CalendarJobKinds.SyncCalendar, ConnectionAlias: account.Id), _lifetime.Token);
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
            Notice = "The action could not be confirmed. Check Today or Queue before trying again.";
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