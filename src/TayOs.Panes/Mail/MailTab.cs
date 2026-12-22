using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Mail;

public sealed class MailTab : ControlPane
{
    [Inject] private IAgentOrchestratorService Orchestrator { get; set; } = default!;
    [Inject] private IMailboxSelection SelectionStore { get; set; } = default!;
    [Inject] private IMailPaneInbox Inbox { get; set; } = default!;
    [Inject] private IMailPaneCleanup Cleanup { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private TimeProvider Time { get; set; } = default!;
    [Inject] private ILogger<MailTab> Logger { get; set; } = default!;

    private MailPaneSession _session = default!;
    private MailInboxState _inbox = default!;
    private MailMessageActions _actions = default!;
    private MailCleanupState _cleanup = default!;
    private MailProviderSelection _selection = default!;
    private MailView _view = MailView.Inbox;
    private int _listRevision;
    private string? _jobFingerprint;
    private PaneDestination? _destination;
    private string? _briefingMailbox;
    private int _briefingVersion;

    protected override string CommandTitle => "Inbox";
    protected override string CommandLabel => "Inbox commands";
    protected override string Badge => $"{_inbox.Overview.NeedsYouTotal} need you";
    private bool ShowsFolder => _view == MailView.Inbox && _inbox.HasMailboxes;

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        var mailboxes = _inbox.Overview.Mailboxes;
        if (ShowsFolder)
        {
            yield return PaneControl.For<MailFilters, MailFiltersData>("inbox-filters", PaneRegion.CommandInfo,
                new(mailboxes, _inbox.Filter, Handle(ApplyFiltersAsync)));
        }

        yield return PaneControl.For<MailRail, MailRailData>("mail-navigation", PaneRegion.Rail,
            new(_inbox.Overview, _inbox.HasMailboxes, _view, _inbox.Folder,
                Handle<PaneInboxGroup>(folder => Run(() => OpenFolder(folder))),
                Handle<MailView>(view => Run(() => _view = view)),
                mailboxes.Select(mailbox => new MailboxCardData(mailbox,
                    MailFormat.Freshness(mailbox, Time.GetUtcNow()), _session.IsActive(mailbox.Alias, MailJobKinds.SyncInbox),
                    _session.IsActive(mailbox.Alias, MailJobKinds.ClassifyMessages), _session.Busy.Contains(mailbox.Alias),
                    Handle(() => _inbox.QueueMailboxJobAsync(mailbox, MailJobKinds.SyncInbox)),
                    Handle(() => _inbox.QueueMailboxJobAsync(mailbox, MailJobKinds.ClassifyMessages)))).ToArray()));

        if (_inbox.Message is { } message)
        {
            yield return new PaneStateControl("inbox-status", PaneRegion.Top, PaneStateKind.Notice, message);
        }

        switch (_view)
        {
            case MailView.Cleanup:
                yield return PaneControl.For<CleanupIntro, bool>("cleanup-intro", PaneRegion.Main, Inbox.SimilarityEnabled);
                foreach (var mailbox in mailboxes.Where(mailbox => mailbox.CanReadMail))
                {
                    yield return PaneControl.For<CleanupMailbox, CleanupMailboxData>($"cleanup-{mailbox.Alias}", PaneRegion.Main,
                        new(mailbox, _cleanup, Handle<Guid?>(planId => Run(() => _cleanup.SetConfirming(planId))),
                            Handle<PaneCleanupPlan>(plan => _cleanup.ApplyAsync(mailbox, plan))));
                }
                if (_cleanup.Message is { } cleanupMessage)
                {
                    yield return new PaneStateControl("cleanup-status", PaneRegion.Main, PaneStateKind.Notice, cleanupMessage);
                }
                break;
            case MailView.Settings:
                yield return PaneControl.For<SettingsView, MailSettingsData>("mail-settings", PaneRegion.Main,
                    new(_selection.SelectedAlias, _selection.StatusMessage, _selection.CanSelect,
                        _selection.CanSelect && _selection.Mailbox is not null && !_selection.Submitting,
                        _selection.Recommendations, _selection.JobMessage, Bind("workiq", _selection.SelectAsync),
                        Bind("personal", _selection.SelectAsync),
                        Handle(() => _selection.QueueAsync(MailJobKinds.ClassifyMessages, "Sync and classify mail")),
                        Handle(() => _selection.QueueAsync(MailJobKinds.SummarizeMessages, "Summarize mail"))));
                break;
            case MailView.Briefing:
                yield return PaneControl.For<InboxBriefingCard, InboxBriefingData>($"inbox-briefing-{_briefingVersion}", PaneRegion.Main,
                    new(_briefingMailbox, Handle(ReloadAsync)));
                break;
            default:
                yield return InboxControl();
                if (ShowsFolder)
                {
                    yield return PaneControl.For<ReadingPane, ReadingPaneData>("reading-pane", PaneRegion.Detail, ReadingData());
                }
                break;
        }
    }

    private PaneControl InboxControl()
    {
        if (!_session.SignedIn)
        {
            return new PaneStateControl("signed-out", PaneRegion.Main, PaneStateKind.Empty, _selection.StatusMessage);
        }
        if (!_inbox.Loaded)
        {
            return new PaneStateControl("loading", PaneRegion.Main, PaneStateKind.Loading, "Loading saved Inbox…");
        }
        if (_inbox.Unavailable)
        {
            return new PaneStateControl("unavailable", PaneRegion.Main, PaneStateKind.Notice, "Saved Inbox data is temporarily unavailable.");
        }
        if (!_inbox.HasMailboxes)
        {
            return new PaneStateControl("no-mailboxes", PaneRegion.Main, PaneStateKind.Empty,
                _inbox.Overview.Mailboxes.Count > 0 ? "Your connected accounts don't have read mail access."
                    : "Connect an Outlook or Gmail account in Accounts to sync your Inbox.");
        }

        var folder = _inbox.Folder;
        return PaneControl.For<MessageList, MailMessageListData>($"inbox-list-{folder}", PaneRegion.Main,
            new(folder, _inbox.Overview.Group(folder).Total, request => _inbox.ProvideMessagesAsync(folder, request),
                _inbox.SelectedKey, Time.GetUtcNow(), _listRevision, Handle<PaneInboxMessage>(message => Run(() => _inbox.Select(message)))));
    }

    private ReadingPaneData ReadingData()
    {
        var selected = _inbox.Selected;
        if (selected is not { } current)
        {
            return new(_inbox.Folder, null);
        }

        var message = current.Message;
        var showsSimilar = _actions.TryGetSimilar(message, out var similar);
        return new(current.Group, message)
        {
            Summarizing = _actions.IsSummarizing(message),
            Summary = _actions.Summary(message),
            CardActions = CardActions,
            ShowsSimilar = showsSimilar,
            Similar = similar,
            OnSummarize = Handle<bool>(thread => _actions.SummarizeAsync(message, thread)),
            OnSetHandled = Handle(() => _actions.SetHandledAsync(message, message.HandledAtUtc is null)),
            OnKeepSender = Bind(message, _actions.KeepSenderAsync),
            OnToggleSimilar = _actions.SimilarityEnabled ? Bind(message, _actions.ToggleSimilarAsync) : default,
        };
    }

    protected override async Task OnInitializedAsync()
    {
        _session = new(Orchestrator, Inbox, Cleanup, Failures, Time, Logger, Context.OwnerId is not null, Lifetime)
        {
            WorkItems = Context.WorkItems,
            ReloadAsync = ReloadAsync,
            RenderAsync = RenderAsync
        };
        _cleanup = new(_session);
        _inbox = new(_session, _cleanup.LoadAsync);
        _actions = new(_session, _inbox);
        _selection = new(_session, SelectionStore);

        await _selection.LoadAsync();
        if (!_session.SignedIn)
        {
            _inbox.Loaded = true;
            return;
        }
        // Syncs, triage and reconnects publish these; the poll fallback also retries a failed load.
        Watch([MailChangeTopics.Inbox(), ChangeTopic.Account()], ReloadAsync);
        await _inbox.LoadAsync(Lifetime);
    }

    protected override async Task OnParametersSetAsync()
    {
        _session.WorkItems = Context.WorkItems;
        // These jobs save results without publishing an Inbox change.
        var fingerprint = string.Join("|", Context.WorkItems
            .Where(item => item.Kind.IsAnyOf(MailJobKinds.ClassifyMessages, MailJobKinds.BuildCleanupPreview,
                MailJobKinds.ApplyCleanupPlan, MailJobKinds.AgenticCleanupTurn))
            .Select(item => $"{item.Id}:{item.Status}:{item.UpdatedAt.UtcTicks}"));
        var changed = _jobFingerprint is not null && fingerprint != _jobFingerprint;
        _jobFingerprint = fingerprint;
        if (_session.SignedIn && changed)
        {
            await ReloadAsync();
        }
        ApplyDestination();
    }

    // A Needs you destination waits for a successful load, so a reload after a failure can still open its message.
    private void ApplyDestination()
    {
        var destination = Navigation?.Current;
        if (destination == _destination || destination?.Section == "needs-you" && (!_inbox.Loaded || _inbox.LoadFailed))
        {
            return;
        }

        _destination = destination;
        switch (destination?.Section)
        {
            case "briefing":
                if (_briefingMailbox != destination.Account)
                {
                    _briefingMailbox = destination.Account;
                    _briefingVersion++;
                }
                _view = MailView.Briefing;
                break;
            case "needs-you":
                OpenFolder(PaneInboxGroup.NeedsYou);
                if (destination is { Account: { } alias, ItemId: { } id })
                {
                    var message = _inbox.Overview.Group(PaneInboxGroup.NeedsYou).Messages
                        .FirstOrDefault(m => m.MailboxAlias == alias && m.MessageId == id);
                    if (message is not null) _inbox.Select(message);
                    else _inbox.Message = "That message is no longer on the Needs you list.";
                }
                break;
        }
    }

    private async Task ReloadAsync()
    {
        if (Lifetime.IsCancellationRequested)
        {
            return;
        }
        await _inbox.LoadAsync(Lifetime);
        _listRevision++;
        ApplyDestination();
        await RenderAsync();
    }

    private async Task ApplyFiltersAsync()
    {
        await _inbox.ApplyFiltersAsync();
        _listRevision++;
    }

    private Task RenderAsync() => Lifetime.IsCancellationRequested ? Task.CompletedTask : InvokeAsync(StateHasChanged);

    private void OpenFolder(PaneInboxGroup group)
    {
        if (_view != MailView.Inbox)
        {
            _inbox.ClearSelection();
        }
        _view = MailView.Inbox;
        _inbox.OpenFolder(group);
    }

    private static Task Run(Action action)
    {
        action();
        return Task.CompletedTask;
    }
}
