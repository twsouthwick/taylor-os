using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using TayOs.Cards;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Pages;
using TayOs.Services;
using TayOs.Today;

namespace TayOs.Components.Panes.Today;

public sealed class TodayTab : TodayPagePane
{
    [Inject] private ILogger<TodayTab> Logger { get; set; } = default!;
    [Inject] private IEnumerable<ISettingsSection> SettingsSections { get; set; } = default!;

    private TodaySetupState _setup = default!;
    private PageLayout? _defaultLayout;

    protected override string? Badge => State.Today?.ToString("ddd, MMM d");
    protected override string HomePageId => TodayPaneView.PaneId;
    protected override PageLayout DefaultLayout => _defaultLayout ??= CreateDefaultLayout();
    protected override bool EmbedAgenda => UsesLegacyOverview && !IsEditingLayout;

    // An uncustomized page in the template's own style keeps Today's original overview; another style renders the default
    // layout in that style.
    private bool UsesLegacyOverview =>
        SavedLayout is null && (PageStyle is null || PageStyle.Id == TodayPaneView.PageTemplate.LayoutStyleId);

    protected override void OnInitialized()
    {
        base.OnInitialized();
        _setup = new TodaySetupState(SettingsSections.ToArray(), Failures, Logger);
        if (Context.OwnerId is { } owner && IsCurrentOwner(owner) && User is { } user && _setup.HasSections)
        {
            WatchUserFeatures(user, () => IsCurrentOwner(owner) ? _setup.LoadAsync(user, Lifetime) : Task.CompletedTask);
        }
    }

    protected override Task OnParametersSetAsync() => Task.WhenAll(base.OnParametersSetAsync(), UpdateSetupAsync());

    private Task UpdateSetupAsync()
    {
        if (!_setup.HasSections || Context.OwnerId is not { } owner || !IsCurrentOwner(owner) || User is not { } user)
        {
            _setup.Reset();
            return Task.CompletedTask;
        }
        return _setup.IsOwner(owner) ? Task.CompletedTask : _setup.LoadAsync(user, Lifetime);
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (DescribeDeletedPage() is { } deleted)
        {
            yield return deleted;
            yield break;
        }

        // The Paper keeps its URL, but Today only promotes it once a source confirms the owner has something to print.
        if (_setup.Confirmed && Context.HiddenPanes?.Contains(NewspaperPaneView.PaneId) != true)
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

        if (_setup.Welcome)
            yield return PaneControl.For<TodaySetupItem, TodaySetupData>("today-setup", PaneRegion.Top, new(true, _setup.Choices()));

        var jobs = TodayJobSummary.From(work);
        var blocks = DescribeBlocks(work, jobs).ToDictionary(control => control.Id, StringComparer.Ordinal);
        foreach (var control in DescribeLayoutEditing(blocks))
            yield return control;
        var editing = IsEditingLayout;
        var legacy = UsesLegacyOverview && !editing;
        if (legacy)
        {
            if (blocks.ContainsKey(TodayBlockInfo.NowNext) || _setup.Welcome || _setup.Loaded && _setup.Choices().Count > 0)
                yield return PaneControl.For<TodayOverviewLayout>("today-overview-style", PaneRegion.Top);
            foreach (var id in new[] { TodayBlockInfo.NowNext, TodayBlockInfo.NeedsYou })
                if (ResolvePageBlock(id, blocks) is { } block)
                    yield return block;
        }

        if (State.ZoneNotice is { } zoneNotice)
            yield return new PaneStateControl("time-zone", PaneRegion.Top, PaneStateKind.Notice, zoneNotice, new("Dismiss", Handle(DismissZoneNoticeAsync)));
        if (State.Notice is { } notice)
            yield return new PaneTextControl("today-notice", PaneRegion.Top, notice, "today-notice", Announce: true);
        if (PageLayoutNotice is { } layoutNotice)
            yield return layoutNotice;

        if (legacy && ResolvePageBlock(TodayBlockInfo.Sources, blocks) is { } sources)
            yield return sources;

        if (!_setup.Welcome && _setup.Loaded && _setup.Choices() is { Count: > 0 } choices)
            yield return PaneControl.For<TodaySetupItem, TodaySetupData>("today-add-sources", PaneRegion.Top, new(false, choices));

        // Setup and recovery stay outside the layout, so they stay visible while editing it.
        if (editing)
        {
            if (DescribeRecovery(work) is { } editingRecovery)
                yield return editingRecovery;
            yield break;
        }

        if (!Features.HasSources && !jobs.HasContent && !_setup.Welcome)
            yield return new PaneStateControl("today-empty", PaneRegion.Intro, PaneStateKind.Empty,
                "No jobs need attention and there are no recommendations.");

        if (!UsesLegacyOverview)
        {
            if (DescribeRecovery(work) is { } recovery)
                yield return recovery;
            yield return RenderPageLayout(SavedLayout ?? DefaultLayout, blocks, PageStyle);
            yield break;
        }

        // Place the same blocks as the editable default, but preserve the legacy shell's rails and reading order.
        foreach (var id in DefaultLayout.BlockIds)
        {
            if (id is TodayBlockInfo.NowNext or TodayBlockInfo.NeedsYou or TodayBlockInfo.Sources ||
                ResolvePageBlock(id, blocks) is not { } control)
                continue;
            yield return LegacyCard(id) is { } card
                ? control with { Region = ToPaneRegion(card.Placement), Order = card.Order }
                : control;
        }
    }

    private PageLayout CreateDefaultLayout() => new(
    [
        new PageRow([new PageColumn(DefaultIds(PaneRegion.Top))]),
        new PageRow([new PageColumn(DefaultIds(PaneRegion.Primary).Concat(DefaultIds(PaneRegion.Side))),
            new PageColumn(DefaultIds(PaneRegion.Main))]),
    ]);

    private IEnumerable<string> DefaultIds(PaneRegion region)
    {
        string[] owned = region switch
        {
            PaneRegion.Top => new[] { TodayBlockInfo.NowNext, TodayBlockInfo.Sources },
            PaneRegion.Primary => [TodayBlockInfo.NeedsYou],
            PaneRegion.Main => [TodayBlockInfo.Agenda],
            PaneRegion.Side => [TodayBlockInfo.Jobs, TodayBlockInfo.Recommendations],
            _ => [],
        };
        return owned.Select(id => (Id: id, Order: 0))
            .Concat(PageBlocks.OfType<PaneControlPageBlock>().Where(block => block.Control.Region == region)
                .Select(block => (block.Info.Id, block.Control.Order)))
            .Concat(PageBlocks.OfType<CardPageBlock>().Select(block => block.Block).OfType<PageBlockCatalog.TodayCardPageBlock>()
                .Where(card => ToPaneRegion(card.Placement) == region).Select(card => (card.Info.Id, card.Order)))
            .OrderBy(block => block.Order).Select(block => block.Id);
    }

    private PageBlockCatalog.TodayCardPageBlock? LegacyCard(string id) =>
        PageBlocks.OfType<CardPageBlock>().FirstOrDefault(block => block.Info.Id == id)?.Block as PageBlockCatalog.TodayCardPageBlock;

    private bool IsCurrentOwner(Guid owner) => Context.OwnerId == owner && User?.Id == owner;

    private static PaneRegion ToPaneRegion(TodayCardPlacement placement) => placement switch
    {
        TodayCardPlacement.Top => PaneRegion.Top,
        TodayCardPlacement.Primary => PaneRegion.Primary,
        TodayCardPlacement.Main => PaneRegion.Main,
        TodayCardPlacement.Side => PaneRegion.Side,
        _ => throw new ArgumentOutOfRangeException(nameof(placement), placement, "Unknown Today card placement."),
    };

    private Task DismissZoneNoticeAsync()
    {
        State.DismissZoneNotice();
        return Task.CompletedTask;
    }
}

/// <summary>Shares one owner-bound Today snapshot and its block actions across the blocks hosted by a page.</summary>
public abstract class TodayPagePane : PageLayoutPane
{
    [Inject] private protected TodayPaneFeatures Features { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ILogger<TodayPagePane> Logger { get; set; } = default!;
    [Inject] private IServiceProvider Services { get; set; } = default!;

    private protected TodayPaneState State { get; private set; } = default!;
    private readonly StoredCards _cards = new();
    private bool _showSources;
    private (string Id, WorkItemStatus Status)[]? _calendarJobs;
    private TodayPaperEditionReader? _paper;
    private string[]? _finishedJobs;

    protected virtual bool EmbedAgenda => false;
    private bool PinRecovery => !EmbedAgenda;

    protected override void OnInitialized()
    {
        State = new TodayPaneState(
            Features.Calendar ? RequireUserFeature<ICalendarPaneSource>() : null,
            Features.Mail ? RequireUserFeature<ITodayPaneInbox>() : null,
            Failures, Clock, Logger, User);
        if (Services.GetService<ITodayPaperSource>() is { } source && Services.GetService<ITodayPaperCurations>() is { } curations)
            _paper = new(source, curations, Failures, Clock, Logger);
        if (Features.Calendar)
            Watch([CalendarChangeTopics.Calendar(), ChangeTopic.Account()], ReloadCalendarsAsync);
        if (Features.Mail)
            Watch([MailChangeTopics.Inbox(), ChangeTopic.Account()], State.LoadInboxAsync);
    }

    protected override Task OnParametersSetAsync()
    {
        var jobs = Context.WorkItems.Where(job => job.Kind == CalendarJobKinds.SyncCalendar)
            .Select(job => (job.Id, job.Status)).ToArray();
        var previous = _calendarJobs;
        _calendarJobs = jobs;
        // A finished job, such as a source refresh, can change the saved stories the edition is built from.
        var finished = Context.WorkItems.Where(job => job.IsTerminal).Select(job => job.Id).Order(StringComparer.Ordinal).ToArray();
        var rebuildEdition = _finishedJobs is { } before && !before.SequenceEqual(finished);
        _finishedJobs = finished;
        var stateLoad = previous is null
            ? State.LoadAsync(Context.WorkItems, JobsChangedAsync)
            // A sync transition can unblock a due refresh. Other job updates only affect the display.
            : Features.Calendar && !previous.SequenceEqual(jobs) ? ReloadCalendarsAsync() : Task.CompletedTask;
        return Task.WhenAll(stateLoad, base.OnParametersSetAsync(), rebuildEdition ? LoadEditionAsync(rebuild: true) : Task.CompletedTask,
            UpdatePageAsync());
    }

    private ITayOsUser? _pageUser;
    private Guid? _pageOwner;
    private int _pageRead;
    private bool _hasPages;

    /// <summary>The page shown when the pane opens at its own route rather than <c>/p/{id}</c>, such as Today's starter page.</summary>
    protected abstract string HomePageId { get; }

    // The shell keys a page by its ID, so the routed page is fixed for the controller's lifetime.
    private string? RoutedPageId => Navigation?.Current is { PaneId: CustomPagePaneView.PaneId, ItemId: var id }
        && PageLayout.IsValidPageId(id) ? id : null;

    protected sealed override string PageId => RoutedPageId ?? HomePageId;

    /// <summary>The owner's page, once read. Null while loading, without page storage, or when the page doesn't exist.</summary>
    private protected CustomPage? Page { get; private set; }
    private protected bool PageLoaded { get; private set; }
    private protected bool PageUnavailable { get; private set; }

    /// <summary>Whether the owner's page storage was read and the page isn't there, such as a starter page the owner deleted.</summary>
    private protected bool PageMissing => _hasPages && PageLoaded && Page is null && !PageUnavailable;

    private protected PageLayoutStyle? PageStyle =>
        Page is { } page ? PageLayoutStyles.Find(page.LayoutStyleId) ?? PageLayoutStyles.Default : null;

    protected override string DisplayTitle => Page?.Title ?? Title;

    private Task UpdatePageAsync()
    {
        var user = User;
        var owner = Context.OwnerId;
        if ((PageLoaded || _pageRead > 0) && ReferenceEquals(user, _pageUser) && owner == _pageOwner)
            return Task.CompletedTask;

        _pageUser = user;
        _pageOwner = owner;
        Page = null;
        PageLoaded = false;
        PageUnavailable = false;
        _hasPages = user?.Features.Get<IUserPages>() is not null;
        if (!_hasPages || owner is not { } currentOwner || currentOwner != user!.Id)
        {
            PageLoaded = true;
            return Task.CompletedTask;
        }

        Watch(IUserPages.Changed, () => ReloadPageAsync(user, currentOwner));
        return ReloadPageAsync(user, currentOwner);
    }

    private bool IsPageOwner(ITayOsUser user, Guid owner) =>
        !Lifetime.IsCancellationRequested && ReferenceEquals(User, user) && user.Id == owner && Context.OwnerId == owner;

    private async Task ReloadPageAsync(ITayOsUser user, Guid owner)
    {
        if (!IsPageOwner(user, owner))
            return;
        var version = ++_pageRead;
        var page = Page;
        var unavailable = false;
        try
        {
            page = await user.Pages.GetAsync(PageId, Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not read page {PageId} ({FailureType}).", PageId, ex.GetType().Name);
            unavailable = true;
        }

        if (version != _pageRead || !IsPageOwner(user, owner))
            return;
        Page = page;
        PageUnavailable = unavailable;
        PageLoaded = true;
        // A page's metadata can change its default layout, such as a template's, so load any blocks it now selects.
        await RefreshSelectedBlocksAsync();
    }

    private protected Task RetryPageAsync() =>
        _pageUser is { } user && _pageOwner is { } owner ? ReloadPageAsync(user, owner) : Task.CompletedTask;

    /// <summary>
    /// Shown in place of a template's starter page that the owner deleted, such as at <c>/today</c>. The template's other
    /// routes, such as The Today Paper, keep working.
    /// </summary>
    private protected PaneControl? DescribeDeletedPage() => !PageMissing ? null :
        new PaneStateControl("page-deleted", PaneRegion.Main, PaneStateKind.Empty,
            $"You deleted your {Title} page. Add it again from Settings › Pages.",
            new("Open Settings › Pages", Bind(new PaneDestination("settings", CustomPagesSection.SectionId), NavigateAsync)));

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || !Features.HasSources && _paper is null) return;
        try
        {
            await using var module = await JS.InvokeAsync<IJSObjectReference>("import", Lifetime, "./_content/TayOs.Panes/today.js");
            var id = await module.InvokeAsync<string>("getTimeZone", Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            var zone = CalendarAgenda.FindZone(id) ?? TimeZoneInfo.Utc;
            State.SetZone(zone, zone.Id != id && zone.Equals(TimeZoneInfo.Utc)
                ? "The device time zone was not recognized. Times are shown in UTC." : null);
            StateHasChanged();
            await LoadEditionAsync();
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
            await LoadEditionAsync();
            StateHasChanged();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
    }

    protected override Task OnPageBlocksSelectedAsync() => LoadEditionAsync();

    // The edition is read only once a page places it and the device time zone is known, as on /today/paper. Job updates
    // reread the curation; a finished job rebuilds the edition from saved sources.
    // Changes while the block isn't placed only mark the edition stale, so placing it again rereads it.
    private Task LoadEditionAsync(bool rebuild = false)
    {
        if (_paper is not { } paper)
            return Task.CompletedTask;
        if (rebuild)
            paper.MarkStale();
        if (User is not { } user || Context.OwnerId != user.Id || State.Time.Zone is not { } zone
            || !IsPageBlockSelected(TodayBlockInfo.Edition) || paper.IsCurrent(user, Clock.GetUtcNow()))
            return Task.CompletedTask;
        if (paper.Watch(user))
            Watch(ChangeTopic.Jobs, () =>
            {
                if (!ReferenceEquals(User, user))
                    return Task.CompletedTask;
                if (IsPageBlockSelected(TodayBlockInfo.Edition))
                    return paper.RefreshAsync(user, zone, State.ZoneNotice, Lifetime);
                paper.MarkStale();
                return Task.CompletedTask;
            });
        return paper.RefreshAsync(user, zone, State.ZoneNotice, Lifetime);
    }

    private protected IEnumerable<PaneControl> DescribeBlocks(IReadOnlyList<WorkItemProgress> work, TodayJobSummary jobs)
    {
        var now = State.Now;
        var inbox = State.DisplayedInbox;
        var agenda = Features.Calendar ? State.CreateAgenda(now) : null;
        var loadingAgenda = State.Accounts is null && State.CalendarError is null
            || State.Accounts is { Length: > 0 } && State.Time.Zone is null;
        var showHighlights = Features.Calendar && (State.HasCalendars || State.Accounts is null && State.CalendarError is null);
        var showAgenda = showHighlights || !PinRecovery && Features.Calendar && (State.CalendarError is not null || State.MissingCalendarAccess.Count > 0);
        var showNeedsYou = Features.Mail && (State.Inbox is not { Mailboxes.Count: 0 } || State.InboxError is not null)
            && (!PinRecovery || State.Inbox is not null || State.InboxError is null);
        if (showHighlights)
            yield return PaneControl.For<TodayNowNextItem, TodayHighlights>(TodayBlockInfo.NowNext, PaneRegion.Top,
                new(agenda, now, State.Time, loadingAgenda, showNeedsYou && (SavedLayout ?? DefaultLayout).Contains(TodayBlockInfo.NeedsYou),
                    inbox?.NeedsYou.Total, State.AgendaPlaceholder(work), State.CalendarWarning(work), State.MissingCalendarAccess,
                    Bind(new PaneDestination("calendar"), NavigateAsync)) { ShowAgenda = EmbedAgenda });
        if (showNeedsYou)
            yield return PaneControl.For<TodayNeedsYouItem, TodayNeedsYouData>(TodayBlockInfo.NeedsYou, showHighlights ? PaneRegion.Primary : PaneRegion.Top,
                new(inbox, State.Working, now, State.InboxError, State.DismissalError, State.UndoLabel, Handle(State.UndoDismissalAsync),
                    Handle<(PaneInboxMessage, PaneInboxDismissal)>(State.DismissMessageAsync), Handle<PaneDestination>(NavigateAsync))
                    { ShowRecovery = !PinRecovery });

        if (Features.HasSources && (State.HasSources || State.CalendarError is not null || State.InboxError is not null))
        {
            var freshness = State.Freshness(work);
            var sources = State.RefreshSources;
            var active = SourceRefresh.ActiveCount(work, sources);
            var sourceLabel = freshness.Label == "Sources" ? "Sources" : $"Sources · {freshness.Label}";
            var toggle = new PaneButton(sourceLabel, Handle(ToggleSourcesAsync))
            {
                AccessibleLabel = freshness.Warning ? $"{sourceLabel} (refresh needed)" : null,
                Class = "today-sources-toggle",
                Pill = true,
                Expanded = _showSources,
                Controls = _showSources ? "today-sources" : null,
                Warning = freshness.Warning,
            };
            TodaySourcesData? content = null;
            if (_showSources)
            {
                var refreshAll = sources.Count > 1
                    ? new PaneButton(active > 0 ? "Refreshing sources…" : "Refresh all sources", Handle(RefreshAllAsync))
                    {
                        Icon = "↻",
                        Class = "today-refresh",
                        Kind = PaneActionKind.Refresh,
                        Busy = active > 0,
                        Warning = freshness.Warning,
                        Disabled = !State.CanRefreshAll(work),
                    }
                    : null;
                content = new(Features, State.Accounts, State.Inbox, work, State.Working, State.Time, State.CalendarError, State.InboxError,
                        Handle<CalendarAccount>(RefreshCalendarAsync), Handle<PaneInboxMailbox>(RefreshInboxAsync), refreshAll,
                        active > 0 ? $"Refreshing {active} of {SourceRefresh.Count(sources.Count, "source", "sources")}…" : null);
            }
            yield return PaneControl.For<TodaySourcesBlock, TodaySourcesBlock.Content>(TodayBlockInfo.Sources, PaneRegion.Top, new(toggle, content));
        }

        // Now / Next carries today's agenda; without it, calendar errors and access gaps still get their own card.
        if (showAgenda && (!showHighlights || !EmbedAgenda))
        {
            yield return PaneControl.For<TodayAgendaItem, TodayAgendaData>(TodayBlockInfo.Agenda, PaneRegion.Main,
                new(agenda, now, State.Time, loadingAgenda, State.AgendaPlaceholder(work), PinRecovery ? null : State.CalendarWarning(work),
                    PinRecovery ? [] : State.MissingCalendarAccess));
        }

        if (jobs.Attention.Count > 0)
            yield return new PaneListControl(TodayBlockInfo.Jobs, PaneRegion.Side, "Jobs need attention", "today-job-attention-heading",
                jobs.Attention.Select(item => new PaneListRow(item.Id, item.Title, $"{item.Source} · {item.Message}",
                    Status: new(item.StatusLabel, StatusTones.For(item.Status)), Actions: JobActions(item))).ToArray()) { CompactCard = true };

        if (_paper is { } paper && User is { } user && IsPageBlockSelected(TodayBlockInfo.Edition))
            yield return PaneControl.For<TodayPaperEditionBlock, TodayPaperEditionBlock.Content>(TodayBlockInfo.Edition, PaneRegion.Main,
                new(paper.Shown(user), paper.Error(user)));

        _cards.NextRender();
        if (jobs.Recommendations.Count > 0)
        {
            var rows = jobs.Recommendations.Select(entry => new TodayRecommendationRow((entry.Source.Id, entry.Item.Id), entry.Item.Title,
                string.IsNullOrWhiteSpace(entry.Item.Description) ? null : entry.Item.Description, $"From {entry.Source.Title}",
                _cards.Read(entry.Item.CardJson))).ToArray();
            // Without a card, keep the shared list exactly as before cards.
            yield return rows.Any(row => row.Card is not null)
                ? PaneControl.For<TodayRecommendations, TodayRecommendationsData>(TodayBlockInfo.Recommendations, PaneRegion.Side, new(rows, CardActions))
                : new PaneListControl(TodayBlockInfo.Recommendations, PaneRegion.Side, "Recommended actions", TodayRecommendations.HeadingId,
                    rows.Select(row => new PaneListRow(row.Key, row.Title, row.Text, row.Source)).ToArray()) { CompactCard = true };
        }
    }

    private protected PaneControl? DescribeRecovery(IReadOnlyList<WorkItemProgress> work)
    {
        var mailboxes = State.Inbox?.Mailboxes ?? [];
        var warnings = new[]
        {
            State.CalendarWarning(work), State.InboxError, State.DismissalError,
            mailboxes.Any(mailbox => mailbox.SyncFailed || mailbox.LastError is not null)
                ? "An Inbox couldn't be refreshed. See Sources for details." : null,
        }.OfType<string>().ToArray();
        var gaps = State.MissingCalendarAccess
            .Select(gap => new TodayRecovery.AccessGap(gap.Alias, gap.DisplayName, "calendars", gap.Access))
            .Concat(mailboxes.Where(mailbox => !mailbox.CanReadMail).Select(mailbox =>
                new TodayRecovery.AccessGap(mailbox.Alias, mailbox.DisplayName, "mail", TayOs.Accounts.ConnectedAccountAccess.MailRead)))
            .ToArray();
        return warnings.Length == 0 && gaps.Length == 0 ? null :
            PaneControl.For<TodayRecovery, TodayRecovery.Content>("today-recovery", PaneRegion.Top, new(warnings, gaps));
    }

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

    private Task JobsChangedAsync() => Lifetime.IsCancellationRequested ? Task.CompletedTask : Context.JobsChanged.InvokeAsync();
    private Task ReloadCalendarsAsync() => State.LoadCalendarsAsync(Context.WorkItems, JobsChangedAsync);
    private Task RefreshAllAsync() => State.RefreshAllAsync(Context.WorkItems, JobsChangedAsync);
    private protected Task NavigateAsync(PaneDestination destination) => Navigation?.Navigate.InvokeAsync(destination) ?? Task.CompletedTask;

    private Task RefreshCalendarAsync(CalendarAccount account) =>
        State.QueueRefreshAsync(CalendarJobKinds.SyncCalendar, account.Id, $"Refresh calendars: {account.Name}", JobsChangedAsync);

    private Task RefreshInboxAsync(PaneInboxMailbox mailbox) =>
        State.QueueRefreshAsync(MailJobKinds.SyncInbox, mailbox.Alias, $"Refresh Inbox: {mailbox.DisplayName}", JobsChangedAsync);

    protected override void DisposeControls() => _ = State?.DisposeAsync().AsTask();
}
