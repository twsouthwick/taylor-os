using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Calendar;

public sealed class CalendarTab : ControlPane
{
    [Inject] private ICalendarPaneSource Calendars { get; set; } = default!;
    [Inject] private IAgentOrchestratorService Orchestrator { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ILogger<CalendarTab> Logger { get; set; } = default!;

    private const string BrowserModule = "./_content/TayOs.Panes/calendar.js";
    private readonly HashSet<CalendarKey> _hidden = [];
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private DateOnly? _date;
    private CalendarEntry? _selected;
    private CalendarAccount[]? _accounts;
    private IReadOnlyList<PaneAccessGap> _missingAccess = [];
    private bool _week = true;
    private bool _browserReady;
    private Task _pendingSave = Task.CompletedTask;
    private bool _busy;
    private bool _loadFailed;
    private string? _refreshError;
    private string? _preferenceError;
    private int _loadVersion;

    private List<RefreshSource> RefreshSources => [.. (_accounts ?? []).Select(RefreshSource.Calendar)];
    private DateTimeOffset Now => TimeZoneInfo.ConvertTime(Clock.GetUtcNow(), _zone);
    private string? PreferenceKey => Context.OwnerId is { } owner ? $"taylor-os.calendar.hidden.{owner:N}" : null;

    protected override async Task OnInitializedAsync()
    {
        Watch([CalendarChangeTopics.Calendar(), ChangeTopic.Account()], LoadAsync);
        await LoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        try
        {
            await using var module = await JS.InvokeAsync<IJSObjectReference>("import", Lifetime, BrowserModule);
            var device = await module.InvokeAsync<CalendarDevice>("getDevice", Lifetime);
            _zone = CalendarAgenda.FindZone(device.TimeZone) ?? TimeZoneInfo.Utc;
            _week = !device.Narrow;
            if (PreferenceKey is { } key)
            {
                var hidden = await module.InvokeAsync<CalendarKey[]>("readHidden", Lifetime, key);
                _hidden.UnionWith(hidden);
            }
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
            Logger.LogWarning(ex, "Cannot read calendar display preferences.");
            _preferenceError = "Calendar display settings could not be restored. Check your browser settings.";
        }
        if (!Lifetime.IsCancellationRequested)
        {
            _browserReady = true;
            StateHasChanged();
            _ = UpdateClockAsync();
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
        if (_preferenceError is { } preferenceError)
        {
            yield return new PaneStateControl("calendar-preference-error", PaneRegion.Primary, PaneStateKind.Error, preferenceError);
        }
        if (_accounts is not { } accounts)
        {
            if (!_loadFailed)
                yield return new PaneStateControl("calendar-loading", PaneRegion.Primary, PaneStateKind.Loading, "Loading saved calendars…");
            yield break;
        }

        var sources = RefreshSources;
        var active = SourceRefresh.ActiveCount(Context.WorkItems, sources);
        var groups = CalendarDisplay.Group(accounts, _hidden);
        var drawer = new CalendarDrawerData(groups, SyncedLabel(accounts),
            active > 0 ? $"Refreshing {SourceRefresh.Count(active, "calendar account", "calendar accounts")}…" : null,
            _busy || sources.Count == 0 || active > 0, !_browserReady, Handle(RefreshAsync), Handle<CalendarKey>(ToggleAsync),
            _missingAccess);
        if (groups.Length == 0)
        {
            yield return PaneControl.For<CalendarEmpty, CalendarEmptyData>("calendar-empty", PaneRegion.Main,
                new(accounts.Length > 0, drawer, Bind(new PaneDestination("accounts"),
                    destination => Navigation?.Navigate.InvokeAsync(destination) ?? Task.CompletedTask)));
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
        var start = _week ? date.AddDays(-((int)date.DayOfWeek + 6) % 7) : date;
        var count = _week ? 7 : 1;
        var days = CalendarDisplay.Days(groups, start, count, _zone);
        yield return PaneControl.For<CalendarSchedule, CalendarScheduleData>("calendar-schedule", PaneRegion.Main,
            new(drawer, days, now, _zone, _week, CalendarDisplay.HasCoverage(groups, start, count, _zone),
                _selected, Bind(-count, MoveAsync), Bind(count, MoveAsync), Handle(() => ShowAsync(null, _week)),
                Bind(date, date => ShowAsync(date, false)), Bind(_date, date => ShowAsync(date, true)),
                Handle<DateOnly>(date => ShowAsync(date, false)), Handle<CalendarEntry>(SelectAsync)));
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
            if (_selected is { } selected && !accounts.Any(account => account.Id == selected.Source.Key.Account))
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

    private Task MoveAsync(int days) => ShowAsync((_date ?? DateOnly.FromDateTime(Now.DateTime)).AddDays(days), _week);

    private Task ShowAsync(DateOnly? date, bool week)
    {
        _date = date;
        _week = week;
        return Task.CompletedTask;
    }

    private Task SelectAsync(CalendarEntry entry)
    {
        _selected = entry;
        return Task.CompletedTask;
    }

    private Task ToggleAsync(CalendarKey calendar)
    {
        if (!_browserReady) return Task.CompletedTask;
        if (!_hidden.Add(calendar)) _hidden.Remove(calendar);
        return PreferenceKey is { } key
            ? _pendingSave = SaveHiddenAsync(_pendingSave, key, _hidden.ToArray())
            : Task.CompletedTask;
    }

    private async Task SaveHiddenAsync(Task precedingSave, string key, CalendarKey[] hidden)
    {
        await precedingSave;
        if (Lifetime.IsCancellationRequested) return;
        _preferenceError = null;
        try
        {
            await using var module = await JS.InvokeAsync<IJSObjectReference>("import", Lifetime, BrowserModule);
            await module.InvokeVoidAsync("writeHidden", Lifetime, key, hidden);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (JSException ex) when (!Lifetime.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "Cannot save the calendar visibility preference.");
            _preferenceError = "Calendar selection changed for this visit but could not be saved in this browser.";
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
