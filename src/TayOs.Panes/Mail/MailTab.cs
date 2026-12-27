using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Mail;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Mail;

public sealed class MailTab : ControlPane
{
    private IAgentOrchestratorService Orchestrator => RequireUserFeature<IAgentOrchestratorService>();
    private IMailboxSelection SelectionStore => RequireUserFeature<IMailboxSelection>();
    private IMailPaneInbox Inbox => RequireUserFeature<IMailPaneInbox>();
    private IMailFolderBrowsing FolderBrowsing => RequireUserFeature<IUserMail>().Folders;
    private IMailPaneCleanup Cleanup => RequireUserFeature<IMailPaneCleanup>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private TimeProvider Time { get; set; } = default!;
    [Inject] private ILogger<MailTab> Logger { get; set; } = default!;

    private MailPaneSession _session = default!;
    private MailInboxState _inbox = default!;
    private WatchedFolderState _folders = default!;
    private MailMessageActions _actions = default!;
    private MailCleanupState _cleanup = default!;
    private MailProviderSelection _selection = default!;
    private MailView _view = MailView.Inbox;
    // Mail opens on the plain Inbox; the Analysis tab holds triage folders, Briefing and Cleanup.
    private bool _analysis;
    private int _listRevision;
    private string? _jobFingerprint;
    private PaneDestination? _destination;
    private string? _briefingMailbox;
    private int _briefingVersion;
    // A message opened from its link, read through its mailbox independently of the loaded folder pages.
    private (string Alias, string MessageId)? _linkKey;
    private PaneInboxSelection? _linked;
    private bool _linkLoading;
    private bool _linkDetailPending;
    private CancellationTokenSource? _linkRead;
    private int _linkVersion;

    protected override string CommandTitle => _view switch
    {
        MailView.WatchedFolder => "Synced folder",
        MailView.Briefing => "Briefing",
        MailView.Cleanup => "Cleanup",
        MailView.Settings => "Mail settings",
        // The Inbox and Analysis tabs under the title already name the section.
        _ => "Mail",
    };
    private string SectionTitle => _analysis ? "Analysis" : "Inbox";
    protected override string CommandLabel => _view switch
    {
        MailView.WatchedFolder => "Folder commands",
        MailView.Inbox => $"{SectionTitle} commands",
        _ => $"{CommandTitle} commands",
    };
    protected override string? Badge => _analysis && _view == MailView.Inbox ? $"{_inbox.Overview.NeedsYouTotal} need you" : null;
    protected override string DetailBackLabel => "Back to messages";
    protected override EventCallback DetailBack => _linkKey is not null && Navigation is { Navigate.HasDelegate: true } navigation
        ? Bind(TabDestination, navigation.Navigate.InvokeAsync)
        : default;
    private PaneDestination TabDestination => TabDestinationFor(_analysis);
    protected override string RailSummary => _view switch
    {
        // The tab and list header already say Inbox, so the plain Inbox summary names only the mailbox.
        MailView.Inbox when ShowsFolder => _analysis
            ? $"{MailInboxState.FolderTitle(_inbox.Folder)} · {MailboxName(_inbox.Filter.Mailbox)}"
            : MailboxName(_inbox.Filter.Mailbox),
        MailView.WatchedFolder when _folders.Active is { } folder =>
            $"{folder.Path[^1].Name} · {MailboxName(folder.Folder.Key.Alias)}",
        MailView.Inbox => SectionTitle,
        _ => CommandTitle,
    };
    private bool ShowsFolder => _view == MailView.Inbox && _inbox.HasMailboxes;
    // A linked message keeps its reading pane, and so its unavailable state, even when no mailbox can read mail.
    private bool ShowsReading => ShowsFolder || _view == MailView.Inbox && _linkKey is not null && _inbox.Loaded && _session.SignedIn;

    private string MailboxName(string? alias) => string.IsNullOrEmpty(alias) ? "All mailboxes"
        : _inbox.Overview.Mailboxes.FirstOrDefault(mailbox => mailbox.Alias == alias)?.DisplayName ?? alias;

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        var mailboxes = _inbox.Overview.Mailboxes;
        yield return PaneControl.For<MailSectionTabs, MailSectionTabsData>("mail-tabs", PaneRegion.CommandInfo,
            new(_analysis, Handle<bool>(SelectTabAsync))) with { Order = -1 };
        yield return PaneControl.For<MailRail, MailRailData>("mail-navigation", PaneRegion.Rail,
            new(_analysis, _inbox.Overview, _inbox.HasMailboxes, _view, _inbox.Folder,
                Handle<PaneInboxGroup>(folder => LeaveLinkAfter(() => OpenFolder(folder))),
                Handle<MailView>(view => LeaveLinkAfter(() => ShowView(view))),
                mailboxes.Select(mailbox => new MailboxCardData(mailbox,
                    MailFormat.Freshness(mailbox, Time.GetUtcNow()), _session.IsActive(mailbox.Alias, MailJobKinds.SyncInbox),
                    _session.IsActive(mailbox.Alias, MailJobKinds.ClassifyMessages), _session.Busy.Contains(mailbox.Alias),
                    Handle(() => _inbox.QueueMailboxJobAsync(mailbox, MailJobKinds.SyncInbox)),
                    Handle(() => _inbox.QueueMailboxJobAsync(mailbox, MailJobKinds.ClassifyMessages)))).ToArray(),
                _folders.Folders, _view == MailView.WatchedFolder ? _folders.Key : null,
                Handle<MailFolderKey>(key => LeaveLinkAfter(() => { _folders.Open(key); ShowView(MailView.WatchedFolder); })))
            {
                Filters = ShowsFolder ? new(mailboxes, _inbox.Filter, Handle(ApplyFiltersAsync)) : null,
            });

        if (_folders.FolderNotice is { } folderNotice)
        {
            yield return new PaneStateControl("watched-folders-status", PaneRegion.Top, PaneStateKind.Notice, folderNotice);
        }

        if (_inbox.Message is { } message)
        {
            yield return new PaneStateControl("inbox-status", PaneRegion.CommandInfo, PaneStateKind.Notice, message);
        }

        switch (_view)
        {
            case MailView.WatchedFolder:
                foreach (var control in DescribeWatchedFolder())
                {
                    yield return control;
                }
                break;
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
                if (ShowsReading)
                {
                    yield return PaneControl.For<ReadingPane, ReadingPaneData>("reading-pane", PaneRegion.Detail, ReadingData());
                }
                break;
        }
    }

    private IEnumerable<PaneControl> DescribeWatchedFolder()
    {
        if (_folders.Active is not { } active)
        {
            yield return new PaneStateControl("folder-removed", PaneRegion.Main, PaneStateKind.Empty, "This folder is no longer synced.");
            yield break;
        }
        var key = active.Folder.Key;
        var search = _folders.Search;
        yield return PaneControl.For<WatchedFolderSearch, WatchedFolderSearchData>("folder-search", PaneRegion.CommandInfo,
            new(search, Handle<string>(value => Run(() => _folders.SetSearch(value)))));
        yield return PaneControl.For<MessageList, MailMessageListData>($"folder-list-{key.Alias.Length}:{key.Alias}{key.FolderId}", PaneRegion.Main,
            new(null, null, request => _folders.ProvideAsync(key, request), _folders.Selected, Time.GetUtcNow(),
                _folders.Revision, Handle<PaneInboxMessage>(message =>
                {
                    ShowDetail();
                    return _folders.ReadAsync(key, message.MessageId);
                }))
            {
                FolderTitle = active.Path[^1].Name,
                EmptyText = !string.IsNullOrWhiteSpace(search) ? "No messages match this search."
                    : active.Folder.HasSynced ? "Nothing here." : "This folder has not synced yet."
            });
        yield return PaneControl.For<WatchedFolderReading, WatchedFolderReadingData>("folder-reading", PaneRegion.Detail,
            new(_folders.Reading, _folders.LoadingMessage, _folders.ReadingNotice));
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
                    : "Connect an account to sync your Inbox.",
                AccountSetupLinks.Action(MailPaneView.PaneId, _analysis ? "mail/analysis" : null));
        }

        if (!_analysis)
        {
            return PaneControl.For<MessageList, MailMessageListData>("inbox-list", PaneRegion.Main,
                new(null, _inbox.Overview.Inbox.Total, _inbox.ProvideInboxAsync, _inbox.SelectedKey, Time.GetUtcNow(), _listRevision,
                    Handle<PaneInboxMessage>(OpenMessageAsync))
                {
                    FolderTitle = "Inbox",
                    ShowsStatus = false,
                    EmptyText = "Your Inbox is empty."
                });
        }
        var folder = _inbox.Folder;
        return PaneControl.For<MessageList, MailMessageListData>($"inbox-list-{folder}", PaneRegion.Main,
            new(folder, _inbox.Overview.Group(folder).Total, request => _inbox.ProvideMessagesAsync(folder, request),
                _inbox.SelectedKey, Time.GetUtcNow(), _listRevision, Handle<PaneInboxMessage>(OpenMessageAsync)));
    }

    private Task OpenMessageAsync(PaneInboxMessage message)
    {
        var destination = _analysis ? PaneDestination.MailAnalysisMessage(message.MailboxAlias, message.MessageId)
            : PaneDestination.MailMessage(message.MailboxAlias, message.MessageId);
        if (Navigation is { Navigate.HasDelegate: true } navigation && navigation.Current != destination)
        {
            return navigation.Navigate.InvokeAsync(destination);
        }
        SelectMessage(message);
        return Task.CompletedTask;
    }

    private void SelectMessage(PaneInboxMessage message)
    {
        _inbox.Select(message);
        ShowDetail();
    }

    private ReadingPaneData ReadingData()
    {
        // The lookup is authoritative for a linked message, so a removed or inaccessible one never shows cached details.
        var linked = _linkKey is { } key && _inbox.SelectedKey == key;
        var selected = linked ? _linked is { } link && !_linkLoading ? (link.Group, link.Message) : null
            : _analysis ? _inbox.Selected
            : _inbox.SelectedInInbox is { } inInbox ? (PaneInboxGroup.LeftAlone, inInbox) : null;
        if (selected is not { } current)
        {
            return new(_analysis ? _inbox.Folder : null, null)
            {
                Loading = linked && _linkLoading,
                Unavailable = linked && !_linkLoading,
                OnBack = DetailBack,
            };
        }

        var message = current.Message;
        if (!_analysis)
        {
            return new(null, message);
        }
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
        _folders = new(_session, FolderBrowsing);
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
        Watch([MailChangeTopics.Folders(), ChangeTopic.Account()], _folders.ReloadAsync);
        await Task.WhenAll(_inbox.LoadAsync(Lifetime), _folders.ReloadAsync());
        ShowLinkDetail();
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
        await ApplyDestinationAsync();
    }

    private async Task ApplyDestinationAsync()
    {
        var destination = Navigation?.Current;
        if (destination == _destination)
        {
            return;
        }

        _destination = destination;
        if (destination is { Section: null or PaneDestination.MailAnalysis, Account: { } alias, ItemId: { } messageId })
        {
            await OpenLinkAsync(alias, messageId, destination.Section == PaneDestination.MailAnalysis);
            return;
        }

        var hadLink = _linkKey is not null;
        ClearLink();
        switch (destination?.Section)
        {
            case PaneDestination.MailBriefingSection:
                SetTab(analysis: true);
                if (_briefingMailbox != destination.Account)
                {
                    _briefingMailbox = destination.Account;
                    _briefingVersion++;
                }
                ShowView(MailView.Briefing);
                break;
            case PaneDestination.MailAnalysis or null:
                var analysis = destination?.Section == PaneDestination.MailAnalysis;
                if (hadLink && analysis == _analysis)
                {
                    // Leaving a message's link, such as with Back, returns to the same list without a selection.
                    _inbox.ClearSelection();
                    CloseDetail();
                }
                else
                {
                    ShowTab(analysis);
                }
                break;
        }
    }

    private static PaneDestination TabDestinationFor(bool analysis) =>
        new(MailPaneView.PaneId, analysis ? PaneDestination.MailAnalysis : null);

    // Each tab has its own address, so switching navigates; the rail's views within a tab don't.
    private Task SelectTabAsync(bool analysis)
    {
        var destination = TabDestinationFor(analysis);
        if (Navigation is { Navigate.HasDelegate: true } navigation && navigation.Current != destination)
        {
            return navigation.Navigate.InvokeAsync(destination);
        }
        ShowTab(analysis);
        return Task.CompletedTask;
    }

    // Opens a tab on its message list: the whole Inbox, or Analysis on Needs you.
    private void ShowTab(bool analysis)
    {
        SetTab(analysis);
        if (analysis)
        {
            OpenFolder(PaneInboxGroup.NeedsYou);
        }
        else
        {
            ShowView(MailView.Inbox);
        }
    }

    private void SetTab(bool analysis)
    {
        if (_analysis == analysis)
        {
            return;
        }
        _analysis = analysis;
        _inbox.ClearSelection();
        CloseDetail();
        ShowView(MailView.Inbox);
    }

    private async Task OpenLinkAsync(string alias, string messageId, bool analysis)
    {
        SetTab(analysis);
        ShowView(MailView.Inbox);
        _linkKey = (alias, messageId);
        _linked = null;
        _linkLoading = true;
        _inbox.SelectKey(alias, messageId);
        var found = await ReadLinkAsync();
        if (_linkKey != (alias, messageId))
        {
            return;
        }
        if (found is not null && _analysis)
        {
            _inbox.OpenFolder(found.Group);
            _inbox.SelectKey(alias, messageId);
        }
        _linkDetailPending = true;
        ShowLinkDetail();
    }

    // A narrow pane can only swap to the reading pane once it's shown, which waits for the first Inbox load. Parameters
    // can be set again, and a link opened, while that load is still running.
    private void ShowLinkDetail()
    {
        if (_linkDetailPending && ShowsReading)
        {
            _linkDetailPending = false;
            ShowDetail();
        }
    }

    // Reads only through the named mailbox. A missing message, or one in a mailbox that can't read mail, is unavailable.
    private async Task<PaneInboxSelection?> ReadLinkAsync()
    {
        if (_linkKey is not { } key)
        {
            return null;
        }
        if (!_session.SignedIn)
        {
            _linkLoading = false;
            return null;
        }
        CancelLinkRead();
        var read = _linkRead = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        var version = ++_linkVersion;
        PaneInboxSelection? found = null;
        try
        {
            found = await Inbox.GetMessageAsync(key.Alias, key.MessageId, read.Token);
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (Failures.IsTransient(exception))
        {
            Logger.LogWarning(exception, "Could not read a linked Inbox message.");
        }
        if (version != _linkVersion || read.IsCancellationRequested)
        {
            return null;
        }
        _linked = found;
        _linkLoading = false;
        return found;
    }

    private void ClearLink()
    {
        CancelLinkRead();
        _linkKey = null;
        _linked = null;
        _linkLoading = false;
        _linkDetailPending = false;
    }

    private void CancelLinkRead()
    {
        _linkRead?.Cancel();
        _linkRead?.Dispose();
        _linkRead = null;
    }

    protected override void DisposeControls() => CancelLinkRead();

    // A view or folder change that hides the linked message leaves its link, so the address matches what's shown.
    private Task LeaveLinkAfter(Action action)
    {
        action();
        if (_linkKey is { } key && (_view != MailView.Inbox || _inbox.SelectedKey != key)
            && Navigation is { Navigate.HasDelegate: true } navigation)
        {
            return navigation.Navigate.InvokeAsync(TabDestination);
        }
        return Task.CompletedTask;
    }

    private async Task ReloadAsync()
    {
        if (Lifetime.IsCancellationRequested)
        {
            return;
        }
        await _inbox.LoadAsync(Lifetime);
        _listRevision++;
        await ReadLinkAsync();
        ShowLinkDetail();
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
        ShowView(MailView.Inbox);
        _inbox.OpenFolder(group);
    }

    private void ShowView(MailView view)
    {
        if (_view == MailView.WatchedFolder && view != _view)
        {
            _folders.ClearReading();
        }
        _view = view;
    }

    private static Task Run(Action action)
    {
        action();
        return Task.CompletedTask;
    }
}
