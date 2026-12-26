using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Messages;

public sealed class MessagesTab : ControlPane
{
    private IMessagesPaneSource Source => RequireUserFeature<IMessagesPaneSource>();
    private IMessagesPaneDigest DigestSource => RequireUserFeature<IMessagesPaneDigest>();
    private IAgentOrchestratorService Orchestrator => RequireUserFeature<IAgentOrchestratorService>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private ILogger<MessagesTab> Logger { get; set; } = default!;

    private MessagesPaneState _state = default!;
    private MessagesView _view = MessagesView.Recent;
    private string? _selectedKey;
    private PaneDestination? _destination;
    // The digest view a conversation was opened from, restored when history returns to the list.
    private MessagesView? _returnView;

    protected override string? Badge =>
        _state.Messages?.Threads.Count(thread => thread.NeedsYou) is > 0 and var count ? $"{count} need you" : null;
    protected override string RailSummary => _view.Label();
    protected override string DetailBackLabel => "Back to conversations";
    // The back button returns to the conversation list; browser history restores a digest view instead.
    protected override EventCallback DetailBack => CanNavigate(out var navigation)
        ? Handle(() =>
        {
            _returnView = null;
            return navigation.Navigate.InvokeAsync(new PaneDestination(MessagesPaneView.PaneId));
        })
        : default;

    protected override async Task OnInitializedAsync()
    {
        _state = new MessagesPaneState(Source, DigestSource, Orchestrator, Failures, Logger);
        Watch(MailChangeTopics.Inbox(), _state.ReloadAsync);
        Watch(ChangeTopic.Account(), ReloadAccountAccessAsync);
        Watch(ChangeTopic.Jobs, _state.RetryFailedDigestAsync);
        await _state.InitializeAsync(Context.WorkItems);
    }

    private async Task ReloadAccountAccessAsync()
    {
        var reload = _state.ReloadAccountAccessAsync();
        StateHasChanged();
        await reload;
    }

    protected override async Task OnParametersSetAsync()
    {
        await _state.SyncJobsAsync(Context.WorkItems);

        var destination = Navigation?.Current;
        if (destination == _destination)
        {
            return;
        }
        _destination = destination;
        if (destination is { PaneId: MessagesPaneView.PaneId, ItemId: { } key })
        {
            ShowConversationView(key);
            await SelectThreadAsync(key);
            return;
        }

        _selectedKey = null;
        _state.ClearSelection();
        CloseDetail();
        if (_returnView is { } view)
        {
            _view = view;
            _returnView = null;
        }
    }

    // Shows the list a conversation belongs to, remembering a digest view so going back returns to it.
    private void ShowConversationView(string key)
    {
        var listed = _state.Messages?.Threads.Any(thread => thread.Key == key) == true ? MessagesView.Recent
            : _state.DigestCards.Any(thread => thread.Key == key) ? MessagesView.Older
            : (MessagesView?)null;
        if (!_view.IsConversations())
        {
            _returnView = _view;
            _view = listed ?? MessagesView.Recent;
        }
        else if (listed == MessagesView.Older || listed == MessagesView.Recent && _view == MessagesView.Older)
        {
            _view = listed.Value;
        }
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (_state.Failed)
        {
            yield return new PaneStateControl("load-failed", PaneRegion.Main, PaneStateKind.Notice,
                "Conversations couldn't be loaded. Try again in a moment.",
                new("Try again", Handle(_state.RetryAsync)) { Disabled = _state.Loading });
        }
        else if (_state.Messages is null)
        {
            yield return new PaneStateControl("loading", PaneRegion.Main, PaneStateKind.Loading, "Loading conversations…");
        }
        else if (_state.Messages.Connections.Count == 0)
        {
            yield return new PaneStateControl("no-account", PaneRegion.Main, PaneStateKind.Empty,
                "Connect an account to see your recent conversations.", AccountSetupLinks.Action(MessagesPaneView.PaneId));
        }
        else
        {
            foreach (var control in DescribeViews(_state.Messages))
            {
                yield return control;
            }
            yield break;
        }

        // A linked conversation is read by its key, so it shows even when the lists can't.
        if (_selectedKey is not null)
        {
            yield return ThreadDetailControl(Clock.GetUtcNow());
        }
    }

    private IEnumerable<PaneControl> DescribeViews(PaneMessages messages)
    {
        var now = Clock.GetUtcNow();
        var recent = _state.Recent;
        var digest = _state.Digest;
        var changeAction = ChangeAction;
        var openThread = Handle<string>(OpenThreadAsync);

        yield return PaneControl.For<MessagesRail, MessagesRailData>("message-views", PaneRegion.Rail,
            new(_view, Handle<MessagesView>(ChangeViewAsync), recent.Count, recent.Count(thread => thread.NeedsYou), _state.DigestCards.Count,
                digest is null ? null : _state.OpenActionCount, digest?.Topics.Count, messages.Connections, now));
        yield return PaneControl.For<ReconnectNotices, IReadOnlyList<PaneMessageConnection>>("message-reconnect", PaneRegion.Top,
            messages.Connections) with { Visible = messages.Connections.Any(connection => connection.State != MessageConnectionState.Connected) };
        var job = _state.DigestJob(Context.WorkItems);
        PaneButton? refresh = _view == MessagesView.Digest ? new("Refresh digest", Handle(RefreshDigestAsync))
        {
            Kind = PaneActionKind.Refresh,
            Class = "refresh-digest",
            AccessibleLabel = "Refresh digest: conversations",
            Disabled = !_state.CanRefresh(Context.WorkItems),
            Busy = job is { IsTerminal: false },
        } : null;
        var digestStatus = new DigestStatusData(job, _state.DigestNotice, digest is not null, refresh);
        if (_view == MessagesView.Digest && (digest is not { Topics.Count: > 0 } || _state.DigestFailed))
        {
            yield return PaneControl.For<DigestStatus, DigestStatusData>("digest-status", PaneRegion.Main, digestStatus);
        }
        if (_state.ActionNotice is { } actionNotice)
        {
            yield return new PaneStateControl("action-notice", PaneRegion.CommandInfo, PaneStateKind.Notice, actionNotice);
        }

        if (_view.IsConversations())
        {
            var (threads, label, emptyText, emptyState, cssClass) = _view switch
            {
                MessagesView.NeedsYou => (recent.Where(thread => thread.NeedsYou).ToArray(), "Conversations that need you",
                    "Nothing needs you right now.", "needs-you-empty", (string?)null),
                MessagesView.Older => (_state.Older, "Older conversations in your digest",
                    "No older conversations in your digest.", "empty", "older-threads"),
                _ => (recent, "Recent conversations", $"No conversations in the last {MessagesText.Days(_state.ActiveWithin)}.", "empty", null),
            };
            yield return threads.Count == 0
                ? new PaneStateControl(emptyState, PaneRegion.Main, PaneStateKind.Empty, emptyText)
                : PaneControl.For<ThreadList, ThreadListData>($"conversation-list-{_view}", PaneRegion.Main,
                    new(threads, messages.Connections, now, _selectedKey, Handle<PaneMessageThread>(thread => OpenAsync(thread.Key)),
                    label, cssClass));
            yield return ThreadDetailControl(now);
        }
        else if (_state.DigestFailed)
        {
            yield return new PaneStateControl("digest-load-failed", PaneRegion.Main, PaneStateKind.Notice,
                "The saved digest couldn't be loaded. Try again in a moment.");
        }
        else if (digest is null)
        {
            yield return _state.DigestLoaded
                ? new PaneStateControl("digest-none", PaneRegion.Main, PaneStateKind.Empty,
                    "No digest yet. Refresh digest to have Copilot summarize your recent conversations by topic.")
                : new PaneStateControl("digest-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading your digest…");
        }
        else if (digest.Topics.Count == 0)
        {
            yield return new PaneStateControl("digest-empty", PaneRegion.Main, PaneStateKind.Empty,
                $"The last digest found no conversations in the last {MessagesText.Days(_state.ActiveWithin)}.");
        }
        else if (_view == MessagesView.ActionItems)
        {
            yield return digest.ActionItems.Count == 0
                ? new PaneStateControl("action-items-none", PaneRegion.Main, PaneStateKind.Empty, "This digest has no action items.")
                : PaneControl.For<ActionItemList, ActionItemListData>("action-items", PaneRegion.Main,
                    new(MessagesPaneState.OrderedForDisplay(digest.ActionItems), _state.IsSaving, CanOpen, openThread, changeAction));
        }
        else
        {
            yield return PaneControl.For<DigestTopics, DigestTopicsData>("digest-topics", PaneRegion.Main,
                new(digest, now, CanOpen, openThread, digestStatus));
        }
    }

    private EventCallback<(PaneActionItem Item, PaneActionItemState State)> ChangeAction =>
        Handle<(PaneActionItem Item, PaneActionItemState State)>(change => _state.SetActionStateAsync(change.Item, change.State));

    // The detail comes from the conversation's own read, so a link opens it even when it isn't listed.
    private PaneControl ThreadDetailControl(DateTimeOffset now)
    {
        var loaded = _selectedKey is not null && _state.SelectedKey == _selectedKey ? _state.SelectedThread : null;
        var unavailable = _selectedKey is not null && _state.SelectedKey == _selectedKey && _state.SelectedUnavailable;
        var selected = loaded?.Thread ?? (_selectedKey is null || unavailable ? null : _state.FindThread(_selectedKey));
        return PaneControl.For<ThreadDetail, ThreadDetailData>("conversation-detail", PaneRegion.Detail,
            new(selected, loaded?.Connection ?? (selected is null ? null : _state.ConnectionFor(selected)), now,
                selected is null ? null : _state.SummaryFor(selected.Key),
                selected is null ? [] : _state.ActionItemsFor(selected.Key), _state.IsSaving, ChangeAction,
                loaded?.Messages, selected is not null && _state.ThreadMessagesFailed)
            {
                HasSelection = _selectedKey is not null,
                Loading = _selectedKey is not null && selected is null && !unavailable && !_state.ThreadMessagesFailed,
                Failed = _selectedKey is not null && selected is null && _state.ThreadMessagesFailed,
            });
    }

    private Task ChangeViewAsync(MessagesView view)
    {
        _view = view;
        _returnView = null;
        // A digest view shows no conversation, so the URL stops naming one; the view stays as chosen.
        return !view.IsConversations() && _selectedKey is not null && CanNavigate(out var navigation)
            ? navigation.Navigate.InvokeAsync(new PaneDestination(MessagesPaneView.PaneId))
            : Task.CompletedTask;
    }

    private bool CanOpen(string key) => _state.FindThread(key) is not null;

    private Task OpenThreadAsync(string key)
    {
        if (CanNavigate(out var navigation) && navigation.Current != MessagesPaneView.Thread(key))
        {
            return navigation.Navigate.InvokeAsync(MessagesPaneView.Thread(key));
        }
        if (Navigation is null)
        {
            _view = _state.Messages?.Threads.Any(thread => thread.Key == key) == true ? MessagesView.Recent : MessagesView.Older;
        }
        else
        {
            ShowConversationView(key);
        }
        return SelectThreadAsync(key);
    }

    // Opening the conversation the URL already names selects it again here, which also retries a failed read.
    private Task OpenAsync(string key) => CanNavigate(out var navigation) && navigation.Current != MessagesPaneView.Thread(key)
        ? navigation.Navigate.InvokeAsync(MessagesPaneView.Thread(key))
        : SelectThreadAsync(key);

    private bool CanNavigate(out PaneNavigation navigation)
    {
        navigation = Navigation!;
        return Navigation is { Navigate.HasDelegate: true };
    }

    private Task SelectThreadAsync(string key)
    {
        _selectedKey = key;
        ShowDetail();
        var load = _state.SelectThreadAsync(key);
        StateHasChanged();
        return load;
    }

    private async Task RefreshDigestAsync()
    {
        if (await _state.RefreshDigestAsync() && !Lifetime.IsCancellationRequested)
        {
            await Context.JobsChanged.InvokeAsync();
        }
    }

    protected override void DisposeControls() => _state?.Dispose();
}
