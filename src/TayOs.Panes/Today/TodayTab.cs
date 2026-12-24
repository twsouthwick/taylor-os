using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using TayOs.Cards;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

public sealed class TodayTab : ControlPane
{
    [CascadingParameter] private Task<AuthenticationState> AuthenticationStateTask { get; set; } = default!;
    [Inject] private IServiceProvider Services { get; set; } = default!;
    [Inject] private TodayPaneFeatures Features { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private IAgentOrchestratorService Orchestrator { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ILogger<TodayTab> Logger { get; set; } = default!;
    [Inject] private PaneViewManager Panes { get; set; } = default!;
    [Inject] private IEnumerable<ITodayCardContributor> TodayCardContributors { get; set; } = default!;

    private TodayPaneState State { get; set; } = default!;
    private readonly StoredCards _cards = new();
    private readonly Dictionary<string, TodayCardResult> _moduleCards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _moduleCardGates = new(StringComparer.Ordinal);
    private ITodayCardContributor[] _todayCardContributors = [];
    private Guid? _moduleCardsOwner;
    private Guid? _moduleCardsUser;
    private bool _moduleCardsOwnerSet;
    private bool _showSources;
    private (string Id, WorkItemStatus Status)[]? _calendarJobs;

    protected override string? Badge => State.Today?.ToString("ddd, MMM d");

    private string RefreshTarget => (Features.Calendar, Features.Mail) switch
    {
        (true, true) => "calendars and Inbox",
        (true, false) => "calendars",
        _ => "Inbox",
    };

    protected override void OnInitialized()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        _todayCardContributors = TodayCardContributors.Where(contributor =>
        {
            if (string.IsNullOrWhiteSpace(contributor.Id) || !ids.Add(contributor.Id))
            {
                Logger.LogWarning("Skipping a Today card contributor with a missing or duplicate ID: {CardId}", contributor.Id);
                return false;
            }
            if (!Enum.IsDefined(contributor.Placement))
            {
                Logger.LogWarning("Skipping Today card {CardId} with an invalid placement.", contributor.Id);
                return false;
            }
            return true;
        }).ToArray();

        State = new TodayPaneState(
            Features.Calendar ? Services.GetRequiredService<ICalendarPaneSource>() : null,
            Features.Mail ? Services.GetRequiredService<ITodayPaneInbox>() : null,
            Orchestrator, Failures, Clock, Logger, AuthenticationStateTask);
        if (Features.Calendar)
            Watch([CalendarChangeTopics.Calendar(), ChangeTopic.Account()], ReloadCalendarsAsync);
        if (Features.Mail)
            Watch([MailChangeTopics.Inbox(), ChangeTopic.Account()], State.LoadInboxAsync);
    }

    protected override async Task OnParametersSetAsync()
    {
        var jobs = Context.WorkItems.Where(job => job.Kind == CalendarJobKinds.SyncCalendar)
            .Select(job => (job.Id, job.Status)).ToArray();
        var previous = _calendarJobs;
        _calendarJobs = jobs;
        var stateLoad = previous is null
            ? State.LoadAsync(Context.WorkItems, JobsChangedAsync)
            // A sync transition can unblock a due refresh. Other job updates only affect the display.
            : Features.Calendar && !previous.SequenceEqual(jobs) ? ReloadCalendarsAsync() : Task.CompletedTask;
        await Task.WhenAll(stateLoad, UpdateModuleCardsAsync());
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || !Features.HasSources) return;
        try
        {
            await using var module = await JS.InvokeAsync<IJSObjectReference>("import", Lifetime, "./_content/TayOs.Panes/today.js");
            var id = await module.InvokeAsync<string>("getTimeZone", Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            var zone = CalendarAgenda.FindZone(id) ?? TimeZoneInfo.Utc;
            State.SetZone(zone, zone.Id != id && zone.Equals(TimeZoneInfo.Utc)
                ? "The device time zone was not recognized. Times are shown in UTC." : null);
            StateHasChanged();
        }
        catch (JSDisconnectedException)
        {
        }
        catch (JSException ex) when (!Lifetime.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "Could not read the device time zone.");
            State.SetZone(TimeZoneInfo.Utc, "The device time zone was unavailable. Times are shown in UTC.");
            StateHasChanged();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return new PaneButtonControl("open-today-paper", PaneRegion.CommandActions,
            new("Open The Today Paper", default) { Href = "today/paper", SameTab = true, Kind = PaneActionKind.Primary });

        if (State.Time.Zone is { } zone)
            yield return new PaneTextControl("device-zone", PaneRegion.CommandInfo, $"Time zone: {zone.Id}", "today-zone");

        var work = Context.WorkItems;
        var running = work.Count(job => !job.IsTerminal);
        if (running > 0)
            yield return new PaneButtonControl("open-queue", PaneRegion.CommandActions, new($"Running · {running}", Bind(new PaneDestination("workstreams"), NavigateAsync))
            {
                AccessibleLabel = $"{running} active jobs. Open Queue",
                Class = "today-jobs-pill",
                Accent = true,
                Pill = true,
            });

        if (Features.HasSources)
        {
            var freshness = State.Freshness(work);
            var sources = State.RefreshSources;
            var active = SourceRefresh.ActiveCount(work, sources);
            yield return new PaneButtonControl("toggle-sources", PaneRegion.CommandActions, new(freshness.Label, Handle(ToggleSourcesAsync))
            {
                AccessibleLabel = $"Sources: {freshness.Label}{(freshness.Warning ? " (refresh needed)" : "")}",
                Class = "today-sources-toggle",
                Pill = true,
                Expanded = _showSources,
                Controls = _showSources ? "today-sources" : null,
                Warning = freshness.Warning,
            });
            if (active > 0)
                yield return new PaneTextControl("refresh-progress", PaneRegion.CommandActions,
                    $"Refreshing {active} of {SourceRefresh.Count(sources.Count, "source", "sources")}…", "today-refresh-progress", Announce: true);
            yield return new PaneButtonControl("refresh-all", PaneRegion.CommandActions, new(active > 0 ? "Refreshing…" : "Refresh", Handle(RefreshAllAsync))
            {
                AccessibleLabel = $"{(active > 0 ? "Refreshing" : "Refresh")} {RefreshTarget}",
                Icon = "↻",
                Class = "today-refresh",
                Kind = PaneActionKind.Refresh,
                Busy = active > 0 && !State.CanRefreshAll(work),
                Warning = freshness.Warning,
                Disabled = !State.CanRefreshAll(work),
            });
        }

        if (State.ZoneNotice is { } zoneNotice)
            yield return new PaneStateControl("time-zone", PaneRegion.Intro, PaneStateKind.Notice, zoneNotice, new("Dismiss", Handle(DismissZoneNoticeAsync)));
        if (State.Notice is { } notice)
            yield return new PaneTextControl("today-notice", PaneRegion.Intro, notice, "today-notice", Announce: true);
        if (_showSources)
            yield return PaneControl.For<TodaySources, TodaySourcesData>("sources", PaneRegion.Intro,
                new(Features, State.Accounts, State.Inbox, work, State.Working, State.Time, State.CalendarError, State.InboxError,
                    Handle<CalendarAccount>(RefreshCalendarAsync), Handle<PaneInboxMailbox>(RefreshInboxAsync)));

        var jobs = TodayJobSummary.From(work);
        if (!Features.HasSources && !jobs.HasContent)
            yield return new PaneStateControl("today-empty", PaneRegion.Intro, PaneStateKind.Empty,
                "No jobs need attention and there are no recommendations.");

        var now = State.Now;
        var inbox = State.DisplayedInbox;
        var agenda = Features.Calendar ? State.CreateAgenda(now) : null;
        var loadingAgenda = State.Accounts is null && State.CalendarError is null
            || State.Accounts is { Length: > 0 } && State.Time.Zone is null;

        if (Features.Calendar)
        {
            yield return PaneControl.For<TodayNowNextItem, TodayHighlights>("today-now-next", PaneRegion.Top,
                new(agenda, now, State.Time, loadingAgenda, Features.Mail, inbox?.NeedsYou.Total));
            yield return PaneControl.For<TodayAgendaItem, TodayAgendaData>("today-agenda", PaneRegion.Main,
                new(agenda, now, State.Time, loadingAgenda, State.AgendaPlaceholder(work), State.CalendarWarning(work),
                    Bind(new PaneDestination("calendar"), NavigateAsync), State.MissingCalendarAccess));
        }

        if (Features.Mail)
            yield return PaneControl.For<TodayNeedsYouItem, TodayNeedsYouData>("today-needs-you", PaneRegion.Primary,
                new(inbox, State.Working, now, State.InboxError, State.DismissalError, State.UndoLabel, Handle(State.UndoDismissalAsync),
                    Handle<(PaneInboxMessage, PaneInboxDismissal)>(State.DismissMessageAsync), Handle<PaneDestination>(NavigateAsync)));

        if (jobs.Attention.Count > 0)
            yield return new PaneListControl("today-job-attention", PaneRegion.Side, "Jobs need attention", "today-job-attention-heading",
                jobs.Attention.Select(item => new PaneListRow(item.Id, item.Title, $"{item.Source} · {item.Message}",
                    Status: new(item.StatusLabel, StatusTones.For(item.Status)), Actions: JobActions(item))).ToArray()) { CompactCard = true };

        _cards.NextRender();
        if (jobs.Recommendations.Count > 0)
        {
            var rows = jobs.Recommendations.Select(entry => new TodayRecommendationRow((entry.Source.Id, entry.Item.Id), entry.Item.Title,
                string.IsNullOrWhiteSpace(entry.Item.Description) ? null : entry.Item.Description, $"From {entry.Source.Title}",
                _cards.Read(entry.Item.CardJson))).ToArray();
            // Without a card, keep the shared list exactly as before cards.
            yield return rows.Any(row => row.Card is not null)
                ? PaneControl.For<TodayRecommendations, TodayRecommendationsData>("today-recommendations", PaneRegion.Side, new(rows, CardActions))
                : new PaneListControl("today-recommendations", PaneRegion.Side, "Recommended actions", TodayRecommendations.HeadingId,
                    rows.Select(row => new PaneListRow(row.Key, row.Title, row.Text, row.Source)).ToArray()) { CompactCard = true };
        }

        foreach (var control in Panes.TodayControls())
            yield return control;

        if (_moduleCardsOwner is { } owner && IsCurrentOwner(owner))
        {
            foreach (var contributor in _todayCardContributors.OrderBy(item => item.Order))
            {
                if (!_moduleCards.TryGetValue(contributor.Id, out var result))
                    continue;

                var region = ToPaneRegion(contributor.Placement);
                if (result.Card is { } card)
                    yield return new PaneCardControl(contributor.Id, region, card)
                    {
                        Order = contributor.Order,
                        Actions = CardActions,
                    };
                else
                    yield return new PaneTextControl(contributor.Id, region, result.FallbackText!)
                    {
                        Order = contributor.Order,
                    };
            }
        }
    }

    private Task UpdateModuleCardsAsync()
    {
        var owner = Context.OwnerId;
        var currentUser = CurrentOwnerId();
        if (_moduleCardsOwnerSet && _moduleCardsOwner == owner && _moduleCardsUser == currentUser)
            return Task.CompletedTask;

        _moduleCardsOwnerSet = true;
        _moduleCardsOwner = owner;
        _moduleCardsUser = currentUser;
        _moduleCards.Clear();
        if (owner is not { } currentOwner || currentUser != currentOwner)
            return Task.CompletedTask;

        var reloads = new List<Task>(_todayCardContributors.Length);
        foreach (var contributor in _todayCardContributors)
        {
            var contributorOwner = currentOwner;
            Watch(contributor.RefreshTopics, () => ReloadModuleCardAsync(contributor, contributorOwner));
            reloads.Add(ReloadModuleCardAsync(contributor, contributorOwner));
        }
        return Task.WhenAll(reloads);
    }

    private async Task ReloadModuleCardAsync(ITodayCardContributor contributor, Guid owner)
    {
        if (!IsCurrentOwner(owner))
            return;

        if (!_moduleCardGates.TryGetValue(contributor.Id, out var gate))
            _moduleCardGates.Add(contributor.Id, gate = new SemaphoreSlim(1, 1));

        try
        {
            await gate.WaitAsync(Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
            return;
        }

        try
        {
            if (!IsCurrentOwner(owner))
                return;

            Card? card;
            string? fallbackText = null;
            try
            {
                card = await contributor.GetCardAsync(Lifetime);
            }
            catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Logger.LogWarning(exception, "Today card {CardId} failed to load; showing its fallback text.", contributor.Id);
                card = null;
                fallbackText = string.IsNullOrWhiteSpace(contributor.FallbackText)
                    ? "This card couldn't be loaded."
                    : contributor.FallbackText;
            }

            if (Lifetime.IsCancellationRequested || !IsCurrentOwner(owner))
                return;

            if (card is null && fallbackText is null)
                _moduleCards.Remove(contributor.Id);
            else
                _moduleCards[contributor.Id] = new(card, fallbackText);
        }
        finally
        {
            gate.Release();
        }
    }

    private bool IsCurrentOwner(Guid owner)
    {
        return Context.OwnerId == owner && CurrentOwnerId() == owner;
    }

    private Guid? CurrentOwnerId()
    {
        try
        {
            return CurrentUser?.User.Id;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static PaneRegion ToPaneRegion(TodayCardPlacement placement) => placement switch
    {
        TodayCardPlacement.Top => PaneRegion.Top,
        TodayCardPlacement.Primary => PaneRegion.Primary,
        TodayCardPlacement.Main => PaneRegion.Main,
        TodayCardPlacement.Side => PaneRegion.Side,
        _ => throw new ArgumentOutOfRangeException(nameof(placement), placement, "Unknown Today card placement."),
    };

    private sealed record TodayCardResult(Card? Card, string? FallbackText);

    private IReadOnlyList<PaneButton> JobActions(WorkItemProgress item)
    {
        var open = new PaneButton("View job", Bind(PaneDestination.WorkstreamJob(item.Id), NavigateAsync))
        {
            AccessibleLabel = $"View {item.Title} in Queue",
            Kind = PaneActionKind.Primary,
        };
        return item.CanRetry ? [open, new("Retry", Bind(item, retry => Context.Retry.InvokeAsync(retry)))] : [open];
    }

    private Task ToggleSourcesAsync()
    {
        _showSources = !_showSources;
        return Task.CompletedTask;
    }

    private Task DismissZoneNoticeAsync()
    {
        State.DismissZoneNotice();
        return Task.CompletedTask;
    }

    private Task JobsChangedAsync() => Lifetime.IsCancellationRequested ? Task.CompletedTask : Context.JobsChanged.InvokeAsync();
    private Task ReloadCalendarsAsync() => State.LoadCalendarsAsync(Context.WorkItems, JobsChangedAsync);
    private Task RefreshAllAsync() => State.RefreshAllAsync(Context.WorkItems, JobsChangedAsync);
    private Task NavigateAsync(PaneDestination destination) => Navigation?.Navigate.InvokeAsync(destination) ?? Task.CompletedTask;

    private Task RefreshCalendarAsync(CalendarAccount account) =>
        State.QueueRefreshAsync(CalendarJobKinds.SyncCalendar, account.Id, $"Refresh calendars: {account.Name}", JobsChangedAsync);

    private Task RefreshInboxAsync(PaneInboxMailbox mailbox) =>
        State.QueueRefreshAsync(MailJobKinds.SyncInbox, mailbox.Alias, $"Refresh Inbox: {mailbox.DisplayName}", JobsChangedAsync);


    protected override void DisposeControls() => _ = State?.DisposeAsync().AsTask();
}
