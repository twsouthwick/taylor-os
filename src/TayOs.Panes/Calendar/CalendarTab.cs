using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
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
    [Inject] private ILogger<CalendarTab> Logger { get; set; } = default!;

    private CalendarAccount[]? _accounts;
    private CalendarChoice[]? _choices;
    private CalendarChangeDraft _draft = new();
    private bool _busy;
    private bool _loadFailed;
    private string? _error;
    private int _loadVersion;

    protected override async Task OnInitializedAsync()
    {
        _draft = _draft with { From = DateOnly.FromDateTime(Clock.GetUtcNow().UtcDateTime) };
        Watch([CalendarChangeTopics.Calendar(), ChangeTopic.Account()], LoadAsync);
        await LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return new PaneTextControl("calendar-change-scope", PaneRegion.Intro,
            "Import or clear appointments in Outlook Calendar. Previewing never changes Outlook. Meetings will not be cancelled and no invitations will be sent.");

        var sources = RefreshSources;
        var active = SourceRefresh.ActiveCount(Context.WorkItems, sources);
        if (SyncedLabel is { } synced)
        {
            yield return new PaneTextControl("calendar-sync-age", PaneRegion.CommandInfo, synced);
        }
        if (active > 0)
        {
            yield return new PaneTextControl("calendar-sync-active", PaneRegion.CommandInfo,
                $"Refreshing {SourceRefresh.Count(active, "calendar account", "calendar accounts")}…", Announce: true);
        }
        yield return new PaneButtonControl("calendar-refresh", PaneRegion.CommandActions,
            new(active > 0 ? "Refreshing calendars…" : "Refresh calendars", Handle(RefreshAsync))
            {
                AccessibleLabel = active > 0 ? "Refreshing calendars" : "Refresh calendars",
                Icon = "↻",
                Disabled = _busy || sources.Count == 0 || active > 0,
            });

        if (_loadFailed)
        {
            yield return new PaneStateControl("calendar-load-failed", PaneRegion.Primary, PaneStateKind.Error,
                "Saved Outlook calendars are temporarily unavailable.");
        }
        if (_error is { } error)
        {
            yield return new PaneStateControl("calendar-action-error", PaneRegion.Primary, PaneStateKind.Error, error);
        }
        switch (_choices)
        {
            case null when !_loadFailed:
                yield return new PaneStateControl("calendar-loading", PaneRegion.Primary, PaneStateKind.Loading, "Loading Outlook calendars…");
                break;
            case []:
                yield return new PaneStateControl("calendar-empty", PaneRegion.Primary, PaneStateKind.Empty,
                    "No Outlook calendars are available yet. Connect Outlook in Accounts, then use Refresh calendars to load them.");
                break;
            case { Length: > 0 } choices:
                yield return PaneControl.For<CalendarChangeForm, CalendarChangeFormData>("calendar-change-form", PaneRegion.Primary,
                    new(choices, _draft, _busy, Handle<CalendarChangeDraft>(UpdateDraftAsync), Handle(PreviewAsync)));
                break;
        }

        var workItems = Context.WorkItems;
        var now = Clock.GetUtcNow();
        foreach (var job in workItems.Where(item => item.Kind.IsAnyOf(CalendarJobKinds.PreviewCalendarChanges, CalendarJobKinds.ApplyCalendarChanges)).Take(12))
        {
            string? review = null;
            PaneButton? apply = null;
            if (job.CalendarPreviewExpires is { } expires && Guid.TryParse(job.Id, out var id))
            {
                if (workItems.Any(item => item.ConfirmedCalendarPreviewId == id))
                {
                    review = "This review has been used.";
                }
                else if (expires > now)
                {
                    review = $"Review expires at {expires:HH:mm} UTC.";
                    apply = new("Apply these reviewed changes", Bind(id, ApplyAsync)) { Disabled = _busy };
                }
                else
                {
                    review = "This review expired. Create a fresh preview.";
                }
            }

            yield return PaneControl.For<CalendarJobReview, CalendarJobReviewData>($"calendar-job-{job.Id}", PaneRegion.Main,
                new(job, review, apply, Bind(job, item => Context.Cancel.InvokeAsync(item))));
        }
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var accounts = await Calendars.ReadAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion)
            {
                return;
            }
            _accounts = accounts;
            _choices = accounts.Where(account => account.SupportsChanges)
                .SelectMany(account => (account.Snapshot?.Calendars ?? []).Select(calendar =>
                    new CalendarChoice($"{account.Id}:{calendar.Id}", $"{account.Name} / {calendar.Name}", new(account.Id, calendar.Id))))
                .ToArray();
            _loadFailed = false;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot load saved Outlook calendars ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested && version == _loadVersion)
            {
                _loadFailed = true;
            }
        }
    }

    private Task UpdateDraftAsync(CalendarChangeDraft draft)
    {
        _draft = draft;
        return Task.CompletedTask;
    }

    private Task PreviewAsync() => QueueAsync(() =>
    {
        var destination = _choices?.FirstOrDefault(choice => choice.Value == _draft.Destination)?.Selection;
        var source = _draft.Import ? _choices?.FirstOrDefault(choice => choice.Value == _draft.Source)?.Selection : null;
        if (destination is null || _draft.From is not { } from || (_draft.Import && source is null))
        {
            throw new CalendarChangeRejectedException("Select the calendars and enter a From date.");
        }
        return Orchestrator.QueueAsync(new(Guid.NewGuid().ToString("N"), "Calendar",
            source is null ? "Review Outlook calendar clear" : "Review Outlook calendar import",
            Kind: CalendarJobKinds.PreviewCalendarChanges, ConnectionAlias: destination.Connection)
        {
            CalendarChange = new(destination, from, _draft.Until, source, source is not null && _draft.RemoveMissing)
        }, Lifetime);
    });

    private Task ApplyAsync(Guid id) => QueueAsync(() => Orchestrator.QueueAsync(new(Guid.NewGuid().ToString("N"),
        "Calendar", "Apply reviewed Outlook calendar changes", Kind: CalendarJobKinds.ApplyCalendarChanges, PreviewJobId: id), Lifetime));

    private IReadOnlyList<RefreshSource> RefreshSources => [.. (_accounts ?? []).Select(RefreshSource.Calendar)];

    private string? SyncedLabel => _accounts switch
    {
        null or [] => null,
        var accounts when accounts.Min(account => account.SyncedAt) is { } oldest =>
            $"Calendars last synced {SourceRefresh.Age(Clock.GetUtcNow() - oldest)}"
                + (accounts.Any(account => account.SyncedAt is null) ? "; some aren't synced yet." : "."),
        _ => "Calendars aren't synced yet.",
    };

    private Task RefreshAsync() => QueueAsync(async () =>
    {
        var result = await SourceRefresh.QueueAsync(Orchestrator, Failures, "Calendar", RefreshSources, Context.WorkItems, Lifetime);
        foreach (var (_, error) in result.Failed)
        {
            Logger.LogWarning("Cannot queue a calendar refresh ({FailureType}).", error.GetType().Name);
        }
        if (result.Failed.Count > 0)
        {
            _error = $"{string.Join(", ", result.Failed.Select(failure => failure.Source.Name))} couldn't be refreshed. Check Accounts, then try again.";
        }
    });

    private async Task QueueAsync(Func<Task> queue)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _error = null;
        try
        {
            await queue();
            if (!Lifetime.IsCancellationRequested)
            {
                await Context.JobsChanged.InvokeAsync();
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (CalendarChangeRejectedException ex)
        {
            _error = ex.Message;
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot queue Outlook calendar changes ({FailureType}).", ex.GetType().Name);
            _error = "The calendar job could not be queued. Check Jobs before trying again.";
        }
        finally
        {
            _busy = false;
        }
    }
}
