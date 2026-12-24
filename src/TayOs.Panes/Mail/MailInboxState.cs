using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.Extensions.Logging;
using TayOs.Models;

namespace TayOs.Components.Panes.Mail;

/// <summary>The list filters, bound by the Mail rail and sent with every Inbox query.</summary>
public sealed class MailInboxFilter
{
    public string Search { get; set; } = "";
    public string Mailbox { get; set; } = "";
    public string Sort { get; set; } = "newest";
    public bool UnreadOnly { get; set; }

    public PaneInboxQuery ToQuery(IReadOnlyDictionary<PaneInboxGroup, int> limits, int? inboxLimit = null) => new(Mailbox, Search,
        UnreadOnly, Sort switch
        {
            "oldest" => PaneInboxSort.Oldest,
            "sender" => PaneInboxSort.Sender,
            "subject" => PaneInboxSort.Subject,
            _ => PaneInboxSort.Newest
        }, limits) { InboxLimit = inboxLimit };
}

/// <summary>
/// The saved Inbox as shown in the pane: the loaded folders, the open folder and selected message, and loading
/// for the virtualized message list. Every action here changes only Taylor OS state.
/// </summary>
public sealed class MailInboxState(MailPaneSession session, Func<IReadOnlyList<PaneInboxMailbox>, Task> loadDependents)
{
    private readonly Dictionary<PaneInboxGroup, int> _limits = [];
    private int? _inboxLimit;
    // Each load takes the next generation; a load that finishes after a newer one started is discarded.
    private int _generation;

    public static IReadOnlyList<(PaneInboxGroup Group, string Title)> Folders { get; } =
    [
        (PaneInboxGroup.NeedsYou, "Needs you"),
        (PaneInboxGroup.SuggestedCleanup, "Suggested cleanup"),
        (PaneInboxGroup.LeftAlone, "Left alone")
    ];

    public MailInboxFilter Filter { get; } = new();
    public PaneInboxOverview Overview { get; private set; } = PaneInboxOverview.Empty;
    public bool Loaded { get; set; }
    public bool Unavailable { get; private set; }
    public bool LoadFailed { get; private set; }
    public string? Message { get; set; }
    public PaneInboxGroup Folder { get; private set; } = PaneInboxGroup.NeedsYou;
    public (string Alias, string MessageId)? SelectedKey { get; private set; }

    public bool HasMailboxes => Loaded && !Unavailable && Overview.Mailboxes.Any(mailbox => mailbox.CanReadMail);

    public static string FolderTitle(PaneInboxGroup group) => Folders.First(folder => folder.Group == group).Title;

    /// <summary>The selected message on the loaded page of the whole Inbox list.</summary>
    public PaneInboxMessage? SelectedInInbox => SelectedKey is { } key
        ? Overview.Inbox.Messages.FirstOrDefault(message => (message.MailboxAlias, message.MessageId) == key)
        : null;

    /// <summary>The selected message and the folder it's in now; marking it handled moves it to Left alone.</summary>
    public (PaneInboxGroup Group, PaneInboxMessage Message)? Selected
    {
        get
        {
            foreach (var page in Overview.Groups)
            {
                foreach (var message in page.Messages)
                {
                    if (SelectedKey == (message.MailboxAlias, message.MessageId))
                    {
                        return (page.Group, message);
                    }
                }
            }
            return null;
        }
    }

    public void OpenFolder(PaneInboxGroup group)
    {
        if (Folder != group)
        {
            SelectedKey = null;
        }
        Folder = group;
    }

    public void Select(PaneInboxMessage message) => SelectKey(message.MailboxAlias, message.MessageId);

    public void SelectKey(string alias, string messageId) => SelectedKey = (alias, messageId);

    public void ClearSelection() => SelectedKey = null;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (!session.SignedIn)
        {
            return;
        }
        var generation = ++_generation;
        try
        {
            var overview = await session.Inbox.GetOverviewAsync(Filter.ToQuery(new Dictionary<PaneInboxGroup, int>(_limits), _inboxLimit), ct);
            if (ct.IsCancellationRequested || generation != _generation)
            {
                return;
            }
            Overview = overview;
            if (LoadFailed)
            {
                Message = null;
            }
            Unavailable = false;
            LoadFailed = false;
            await loadDependents(overview.Mailboxes.Where(mailbox => mailbox.CanReadMail).ToArray());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            if (generation != _generation)
            {
                return;
            }
            // Keep showing what was last loaded.
            session.Logger.LogWarning(exception, "Could not load saved Inbox data.");
            Unavailable = Overview.Mailboxes.Count == 0;
            Message = "Saved Inbox data could not be refreshed.";
            LoadFailed = true;
        }
        Loaded = true;
    }

    /// <summary>Starts the folders over from their first page with the current filters.</summary>
    public Task ApplyFiltersAsync()
    {
        _limits.Clear();
        _inboxLimit = null;
        return LoadAsync(session.Lifetime);
    }

    /// <summary>
    /// Serves the open folder's rows from the loaded page and, when the list scrolls past it, raises that folder's
    /// limit by whole pages and reloads, so only what's been scrolled to is fetched and rendered.
    /// </summary>
    public async ValueTask<ItemsProviderResult<PaneInboxMessage>> ProvideMessagesAsync(PaneInboxGroup group, ItemsProviderRequest request)
    {
        var page = Overview.Group(group);
        var needed = Math.Min(request.StartIndex + request.Count, page.Total);
        if (needed > page.Messages.Count && !LoadFailed)
        {
            var pageSize = Math.Max(1, session.Inbox.PageSize);
            _limits[group] = (needed + pageSize - 1) / pageSize * pageSize;
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime, request.CancellationToken);
            await LoadAsync(operation.Token);
            page = Overview.Group(group);
            await session.RenderAsync();
        }
        return new(page.Messages.Skip(request.StartIndex).Take(request.Count).ToArray(), page.Total);
    }

    /// <summary>Serves the whole Inbox list the same way <see cref="ProvideMessagesAsync"/> serves a folder.</summary>
    public async ValueTask<ItemsProviderResult<PaneInboxMessage>> ProvideInboxAsync(ItemsProviderRequest request)
    {
        var page = Overview.Inbox;
        var needed = Math.Min(request.StartIndex + request.Count, page.Total);
        if (needed > page.Messages.Count && !LoadFailed)
        {
            var pageSize = Math.Max(1, session.Inbox.PageSize);
            _inboxLimit = (needed + pageSize - 1) / pageSize * pageSize;
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime, request.CancellationToken);
            await LoadAsync(operation.Token);
            page = Overview.Inbox;
            await session.RenderAsync();
        }
        return new(page.Messages.Skip(request.StartIndex).Take(request.Count).ToArray(), page.Total);
    }

    public async Task QueueMailboxJobAsync(PaneInboxMailbox mailbox, JobKind kind)
    {
        if (!session.Busy.Add(mailbox.Alias))
        {
            return;
        }
        try
        {
            var job = await session.Orchestrator.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail",
                $"{(kind == MailJobKinds.SyncInbox ? "Sync" : "Classify")} {mailbox.DisplayName}", Kind: kind, ConnectionAlias: mailbox.Alias),
                session.Lifetime);
            Message = $"{job.Title}: {job.StatusLabel}.";
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Database unavailable while queueing Inbox job {Kind}.", kind);
            Message = "The job could not be confirmed. Check Queue before trying again.";
        }
        catch (InvalidOperationException exception)
        {
            session.Logger.LogWarning(exception, "Could not queue Inbox job {Kind}.", kind);
            Message = "Could not start the job. Check the account in Accounts.";
        }
        finally
        {
            session.Busy.Remove(mailbox.Alias);
            await session.RenderAsync();
        }
    }
}
