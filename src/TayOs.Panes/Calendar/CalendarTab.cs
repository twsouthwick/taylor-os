using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Calendar;

public sealed class CalendarTab : ControlPane
{
    private ICalendarPaneSource Calendars => RequireUserFeature<ICalendarPaneSource>();
    private IAgentOrchestratorService Orchestrator => RequireUserFeature<IAgentOrchestratorService>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ILogger<CalendarTab> Logger { get; set; } = default!;

    private const string BrowserModule = "./_content/TayOs.Panes/calendar.js";
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private TimeZoneInfo _deviceZone = TimeZoneInfo.Utc;
    private int _zoneVersion;
    private DateOnly? _date;
    private CalendarEntry? _selected;
    private CalendarAccount[]? _accounts;
    private IReadOnlyList<PaneAccessGap> _missingAccess = [];
    private CalendarView _view = CalendarView.Week;
    private bool _browserReady;
    private bool _busy;
    private bool _loadFailed;
    private string? _refreshError;
    private string? _selectionError;
    private bool _selectionBusy;
    private int _loadVersion;

    private List<RefreshSource> RefreshSources => [.. (_accounts ?? []).Where(account => account.CanRefresh).Select(RefreshSource.Calendar)];
    private DateTimeOffset Now => TimeZoneInfo.ConvertTime(Clock.GetUtcNow(), _zone);

    protected override async Task OnInitializedAsync()
    {
        Watch([CalendarChangeTopics.Calendar(), ChangeTopic.Account()], LoadAsync);
        if (User?.Features.Get<IUserDisplayPreferences>() is not null)
            Watch(IUserDisplayPreferences.Changed, ApplyDisplayZoneAsync);
        await LoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        try
        {
            await using var module = await JS.InvokeAsync<IJSObjectReference>("import", Lifetime, BrowserModule);
            var device = await module.InvokeAsync<CalendarDevice>("getDevice", Lifetime);
            _deviceZone = CalendarAgenda.FindZone(device.TimeZone) ?? TimeZoneInfo.Utc;
            _view = device.Narrow ? CalendarView.Day : CalendarView.Week;
        }
        catch (JSDisconnectedException)
        {
            return;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (JSException ex) when (!Lifetime.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "Cannot read the device's time zone; showing UTC.");
        }
        if (!Lifetime.IsCancellationRequested)
        {
            _zone = _deviceZone;
            _browserReady = true;
            await ApplyDisplayZoneAsync();
            if (Lifetime.IsCancellationRequested) return;
            StateHasChanged();
            _ = UpdateClockAsync();
        }
    }

    private async Task ApplyDisplayZoneAsync()
    {
        if (!_browserReady || User?.Features.Get<IUserDisplayPreferences>() is not { } store) return;
        var version = ++_zoneVersion;
        try
        {
            var display = await store.GetAsync(Lifetime);
            if (version == _zoneVersion && !Lifetime.IsCancellationRequested)
            {
                var zone = display.TimeZone ?? _deviceZone;
                if (zone.Id != _zone.Id)
                {
                    _zone = zone;
                    if (_selected is { } selected)
                        _selected = CalendarDisplay.Project(selected.Event, selected.Source, selected.AccountName, zone);
                }
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not read the display time zone ({FailureType}).", ex.GetType().Name);
        }
    }

    private async Task UpdateClockAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), Clock);
        try
        {
            while (await timer.WaitForNextTickAsync(Lifetime))
            {
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (_loadFailed)
        {
            yield return new PaneStateControl("calendar-load-failed", PaneRegion.Primary, PaneStateKind.Error,
                "Saved calendars are temporarily unavailable.", new("Try again", Handle(LoadAsync)));
        }
        if (_refreshError is { } refreshError)
        {
            yield return new PaneStateControl("calendar-refresh-error", PaneRegion.Primary, PaneStateKind.Error, refreshError);
        }
        if (_accounts is not { } accounts)
        {
            if (!_loadFailed)
                yield return new PaneStateControl("calendar-loading", PaneRegion.Primary, PaneStateKind.Loading, "Loading saved calendars…");
            yield break;
        }

        var sources = RefreshSources;
        var active = SourceRefresh.ActiveCount(Context.WorkItems, sources);
        var groups = CalendarDisplay.Group(accounts);
        var drawer = new CalendarDrawerData(groups, SyncedLabel(accounts),
            active > 0 ? $"Refreshing {SourceRefresh.Count(active, "calendar account", "calendar accounts")}…" : null,
            _busy || sources.Count == 0 || active > 0, Handle(RefreshAsync), Bind(AccountSetupLinks.AccountsDestination,
                destination => Navigation?.Navigate.InvokeAsync(destination) ?? Task.CompletedTask), _missingAccess,
            CalendarDisplay.SelectionGroups(accounts), Handle<CalendarSelection>(SetIncludedAsync), _selectionBusy, _selectionError);
        if (groups.Length == 0)
        {
            var kind = accounts.Length == 0 ? CalendarEmptyKind.NoAccounts
                : accounts.Any(account => account.Snapshot is { Calendars.Length: > 0 }) ? CalendarEmptyKind.NoneSelected
                : CalendarEmptyKind.NotSynced;
            yield return PaneControl.For<CalendarEmpty, CalendarEmptyData>("calendar-empty", PaneRegion.Main, new(kind, drawer));
            yield break;
        }
        if (!_browserReady)
        {
            yield return new PaneStateControl("calendar-loading", PaneRegion.Primary, PaneStateKind.Loading, "Loading calendar view…");
            yield break;
        }

        var now = Now;
        var today = DateOnly.FromDateTime(now.DateTime);
        var date = _date ?? today;
        var week = _view != CalendarView.Day;
        var start = week ? date.AddDays(-((int)date.DayOfWeek + 6) % 7) : date;
        var count = week ? 7 : 1;
        var days = CalendarDisplay.Days(groups, start, count, _zone);
        yield return PaneControl.For<CalendarSchedule, CalendarScheduleData>("calendar-schedule", PaneRegion.Main,
            new(drawer, days, now, _zone, _view, CalendarDisplay.HasCoverage(groups, start, count, _zone),
                _selected, Bind(-count, MoveAsync), Bind(count, MoveAsync), Handle(() => ShowAsync(null, _view)),
                Handle<CalendarView>(view => ShowAsync(view == CalendarView.Day ? date : _date, view)),
                Handle<DateOnly>(date => ShowAsync(date, CalendarView.Day)), Handle<CalendarEntry>(SelectAsync)));
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var accounts = await Calendars.ReadAsync(Lifetime);
            var missingAccess = await Calendars.ReadMissingReadAccessAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;
            _accounts = accounts;
            _missingAccess = missingAccess;
            // Drop an open event once its account is removed or its calendar is deselected.
            if (_selected is { } selected && !accounts.Any(account => account.Id == selected.Source.Key.Account
                    && account.Snapshot?.Calendars.Any(calendar => calendar.Id == selected.Source.Key.Id) == true
                    && !account.Excluded.Contains(selected.Source.Key.Id)))
                _selected = null;
            _loadFailed = false;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot load saved calendars ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested && version == _loadVersion)
                _loadFailed = true;
        }
    }

    private Task MoveAsync(int days) => ShowAsync((_date ?? DateOnly.FromDateTime(Now.DateTime)).AddDays(days), _view);

    private Task ShowAsync(DateOnly? date, CalendarView view)
    {
        _date = date;
        _view = view;
        return Task.CompletedTask;
    }

    private Task SelectAsync(CalendarEntry entry)
    {
        _selected = entry;
        return Task.CompletedTask;
    }

    private async Task SetIncludedAsync(CalendarSelection selection)
    {
        if (_selectionBusy || Lifetime.IsCancellationRequested)
            return;

        _selectionBusy = true;
        _selectionError = null;
        try
        {
            if (!await Calendars.SetIncludedAsync(selection.Key.Account, selection.Key.Id, selection.Included, Lifetime))
            {
                _selectionError = "That calendar couldn't be changed. Refresh the list and try again.";
                return;
            }

            await LoadAsync();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot change a calendar selection ({FailureType}).", ex.GetType().Name);
            _selectionError = "That calendar couldn't be changed. Refresh the list and try again.";
        }
        finally
        {
            _selectionBusy = false;
        }
    }

    private string? SyncedLabel(CalendarAccount[] accounts) => accounts switch
    {
        [] => null,
        _ when accounts.Min(account => account.SyncedAt) is { } oldest =>
            $"Last synced {SourceRefresh.Age(Clock.GetUtcNow() - oldest)}"
                + (accounts.Any(account => account.SyncedAt is null) ? "; some accounts aren't synced yet." : "."),
        _ => "Calendars aren't synced yet.",
    };

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        _refreshError = null;
        try
        {
            var result = await SourceRefresh.QueueAsync(Orchestrator, Failures, "Calendar", RefreshSources, Context.WorkItems, Lifetime);
            foreach (var (_, error) in result.Failed)
            {
                Logger.LogWarning("Cannot queue a calendar refresh ({FailureType}).", error.GetType().Name);
            }
            if (result.Failed.Count > 0)
            {
                _refreshError = $"{string.Join(", ", result.Failed.Select(failure => failure.Source.Name))} couldn't be refreshed. Check Accounts, then try again.";
            }
            if (!Lifetime.IsCancellationRequested)
                await Context.JobsChanged.InvokeAsync();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot queue a calendar refresh ({FailureType}).", ex.GetType().Name);
            _refreshError = "The calendar refresh could not be queued. Check Jobs before trying again.";
        }
        finally
        {
            _busy = false;
        }
    }
}
