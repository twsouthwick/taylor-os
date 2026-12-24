using Microsoft.Extensions.Logging;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Messages;

/// <summary>
/// Loads the owner's recent conversations and saved digest, follows digest refreshes and saves action item marks.
/// It reads Taylor OS's saved copy only: nothing here contacts or changes a mailbox.
/// </summary>
public sealed class MessagesPaneState(IMessagesPaneSource source, IMessagesPaneDigest digestSource,
    IAgentOrchestratorService orchestrator, IPaneFailures failures, ILogger logger) : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<string> _savingActions = new(StringComparer.Ordinal);
    private string? _jobsFingerprint;
    private string? _digestFingerprint;
    private bool _retryDigest;
    private int _loadVersion;
    private int _digestVersion;
    private int _digestCardsVersion;
    private int _threadVersion;
    private CancellationTokenSource? _threadRead;
    private IReadOnlySet<string> _digestCardKeys = new HashSet<string>();
    private WorkItemProgress? _queuedDigest;

    public TimeSpan ActiveWithin => source.ActiveWithin;

    public PaneMessages? Messages { get; private set; }

    public bool Failed { get; private set; }

    public bool Loading { get; private set; }

    public PaneMessageDigest? Digest { get; private set; }

    public bool DigestLoaded { get; private set; }

    public bool DigestFailed { get; private set; }

    public bool Refreshing { get; private set; }

    public string? DigestNotice { get; private set; }

    public string? ActionNotice { get; private set; }

    /// <summary>Cards for digest threads that aren't among the recent conversations.</summary>
    public IReadOnlyList<PaneMessageThread> DigestCards { get; private set; } = [];

    /// <summary>The selected conversation, which is loaded or loading.</summary>
    public string? SelectedKey { get; private set; }

    /// <summary>The selected conversation with its saved messages; null while loading, when it failed or when it's unavailable.</summary>
    public PaneThreadDetail? SelectedThread { get; private set; }

    /// <summary>The selected conversation's read finished: it isn't the owner's or no longer exists.</summary>
    public bool SelectedUnavailable { get; private set; }

    public bool ThreadMessagesFailed { get; private set; }

    public bool IsSaving(PaneActionItem item) => _savingActions.Contains(item.Key);

    /// <summary>The refresh this pane queued, else the most recent one, so its progress and outcome are shown.</summary>
    public WorkItemProgress? DigestJob(IReadOnlyList<WorkItemProgress> jobs) => _queuedDigest is { } queued
        ? jobs.FirstOrDefault(item => item.Id == queued.Id) ?? queued
        : jobs.Where(item => item.Kind == MailJobKinds.DigestMessages).MaxBy(item => item.UpdatedAt);

    public bool CanRefresh(IReadOnlyList<WorkItemProgress> jobs) => !Refreshing && DigestJob(jobs) is not { IsTerminal: false };

    public IReadOnlyList<PaneMessageThread> Recent => Ordered(Messages?.Threads ?? []).ToArray();

    public IReadOnlyList<PaneMessageThread> Older => Ordered(DigestCards).ToArray();

    /// <summary>The conversation with this key, from the recent list or the digest's older cards.</summary>
    public PaneMessageThread? FindThread(string key) =>
        Messages?.Threads.FirstOrDefault(thread => thread.Key == key) ?? DigestCards.FirstOrDefault(thread => thread.Key == key);

    public PaneMessageConnection? ConnectionFor(PaneMessageThread thread) =>
        Messages?.Connections.FirstOrDefault(connection => connection.Alias == thread.ConnectionAlias);

    /// <summary>The digest's summary of a conversation, when it has one.</summary>
    public PaneDigestThread? SummaryFor(string key) =>
        Digest?.Topics.SelectMany(topic => topic.Threads).FirstOrDefault(thread => thread.Key == key);

    public IReadOnlyList<PaneActionItem> ActionItemsFor(string key) =>
        OrderedForDisplay(Digest?.ActionItems.Where(item => item.ThreadKey == key && item.State != PaneActionItemState.Dismissed) ?? []);

    public int OpenActionCount => Digest?.ActionItems.Count(item => item.State == PaneActionItemState.Open) ?? 0;

    public async Task InitializeAsync(IReadOnlyList<WorkItemProgress> jobs)
    {
        _jobsFingerprint = JobsFingerprint(jobs);
        _digestFingerprint = DigestFingerprint(jobs);
        await Task.WhenAll(LoadAsync(), LoadDigestAsync());
    }

    public async Task SyncJobsAsync(IReadOnlyList<WorkItemProgress> jobs)
    {
        // Reload the saved conversations when an Inbox sync or classification job changes state.
        var fingerprint = JobsFingerprint(jobs);
        if (fingerprint != _jobsFingerprint)
        {
            _jobsFingerprint = fingerprint;
            await LoadAsync();
        }

        // Once the queued refresh shows up in the jobs list, follow it there; the optimistic copy is no longer needed.
        if (_queuedDigest is { } queued && jobs.Any(item => item.Id == queued.Id))
        {
            _queuedDigest = null;
        }

        // Reload the saved digest when a digest refresh finishes.
        var digestFingerprint = DigestFingerprint(jobs);
        if (digestFingerprint != _digestFingerprint)
        {
            _digestFingerprint = digestFingerprint;
            await LoadDigestAsync();
        }
    }

    /// <summary>Reloads the saved conversations, and the selected conversation, after the Inbox changes.</summary>
    public Task ReloadAsync() => SelectedKey is { } key ? Task.WhenAll(LoadAsync(), LoadThreadAsync(key, keep: true)) : LoadAsync();

    /// <summary>
    /// Reads one of the owner's conversations by its key, whether or not it's listed. Nothing is read from a mailbox and
    /// nothing is changed.
    /// </summary>
    public Task SelectThreadAsync(string key) => key == SelectedKey && (SelectedThread is not null || SelectedUnavailable)
        ? Task.CompletedTask : LoadThreadAsync(key, keep: false);

    /// <summary>Forgets the selected conversation and cancels its read.</summary>
    public void ClearSelection()
    {
        CancelThreadRead();
        _threadVersion++;
        SelectedKey = null;
        SelectedThread = null;
        SelectedUnavailable = false;
        ThreadMessagesFailed = false;
    }

    private async Task LoadThreadAsync(string key, bool keep)
    {
        var version = ++_threadVersion;
        keep &= key == SelectedKey;
        if (!keep)
        {
            // A different conversation's read is obsolete.
            CancelThreadRead();
            SelectedThread = null;
            SelectedUnavailable = false;
        }
        SelectedKey = key;
        ThreadMessagesFailed = false;
        _threadRead ??= CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _threadRead.Token;
        try
        {
            var thread = await source.ReadThreadAsync(key, ct);
            if (version == _threadVersion)
            {
                SelectedThread = thread;
                SelectedUnavailable = thread is null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (failures.IsTransient(exception) || failures.IsSavedDataUnavailable(exception))
        {
            logger.LogWarning("Could not load a conversation.");
            if (version == _threadVersion && SelectedThread is null)
            {
                ThreadMessagesFailed = true;
            }
        }
    }

    private void CancelThreadRead()
    {
        _threadRead?.Cancel();
        _threadRead?.Dispose();
        _threadRead = null;
    }

    internal Task ReloadAccountAccessAsync()
    {
        // Unlike an Inbox refresh, an access change must not keep stale content if the reload fails.
        Messages = null;
        Failed = false;
        Digest = null;
        DigestLoaded = false;
        DigestFailed = false;
        DigestCards = [];
        _digestCardKeys = new HashSet<string>();
        _digestCardsVersion++;
        return SelectedKey is { } key
            ? Task.WhenAll(LoadAsync(), LoadDigestAsync(), LoadThreadAsync(key, keep: false))
            : Task.WhenAll(LoadAsync(), LoadDigestAsync());
    }

    /// <summary>Retries a digest load that failed, which otherwise waits for the next completed digest job.</summary>
    public Task RetryFailedDigestAsync() => _retryDigest ? LoadDigestAsync() : Task.CompletedTask;

    public async Task RetryAsync()
    {
        if (!Loading)
        {
            await LoadAsync();
        }
    }

    /// <summary>Queues a digest refresh; true when one was queued, so the jobs list should update.</summary>
    public async Task<bool> RefreshDigestAsync()
    {
        if (Refreshing)
        {
            return false;
        }

        Refreshing = true;
        DigestNotice = null;
        try
        {
            // A refresh already queued or running is returned instead of starting another.
            _queuedDigest = await orchestrator.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "messages",
                "Refresh Messages digest", Kind: MailJobKinds.DigestMessages), _lifetime.Token);
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (failures.IsTransient(exception))
        {
            logger.LogWarning("Could not confirm a Messages digest refresh.");
            DigestNotice = "The refresh couldn't be confirmed. Check Queue before trying again.";
        }
        catch (Exception exception) when (exception is InvalidOperationException || failures.IsSavedDataUnavailable(exception))
        {
            logger.LogWarning("Could not queue a Messages digest refresh.");
            DigestNotice = "The digest refresh couldn't be started. Try again in a moment.";
        }
        finally
        {
            Refreshing = false;
        }

        return false;
    }

    /// <summary>Saves a done, dismissed or reopened mark in Taylor OS only; nothing is sent or written to a provider.</summary>
    public async Task SetActionStateAsync(PaneActionItem item, PaneActionItemState state)
    {
        if (!_savingActions.Add(item.Key))
        {
            return;
        }

        ActionNotice = null;
        try
        {
            if (await digestSource.SetActionItemStateAsync(item.Key, state, _lifetime.Token))
            {
                if (Digest is { } digest)
                {
                    Digest = digest with
                    {
                        ActionItems = digest.ActionItems.Select(existing => existing.Key == item.Key ? existing with { State = state } : existing).ToArray()
                    };
                }
            }
            else
            {
                ActionNotice = "That action item is no longer in your digest.";
                await LoadDigestAsync();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (failures.IsTransient(exception) || failures.IsSavedDataUnavailable(exception))
        {
            logger.LogWarning("Could not save an action item mark.");
            ActionNotice = "That change couldn't be saved. Try again in a moment.";
        }
        finally
        {
            _savingActions.Remove(item.Key);
        }
    }

    /// <summary>Open items first, then done ones; each by stated due date, soonest first, then the most recent conversations.</summary>
    public static IReadOnlyList<PaneActionItem> OrderedForDisplay(IEnumerable<PaneActionItem> items)
    {
        var list = items.ToList();
        return [.. Ordered(list.Where(item => item.State == PaneActionItemState.Open)),
            .. Ordered(list.Where(item => item.State == PaneActionItemState.Done)),
            .. Ordered(list.Where(item => item.State == PaneActionItemState.Dismissed))];
    }

    private static IEnumerable<PaneActionItem> Ordered(IEnumerable<PaneActionItem> items) => items
        .OrderBy(item => item.Due is null)
        .ThenBy(item => item.Due)
        .ThenByDescending(item => item.LatestActivity)
        .ThenBy(item => item.Key, StringComparer.Ordinal);

    private static IEnumerable<PaneMessageThread> Ordered(IEnumerable<PaneMessageThread> threads) => threads
        .OrderByDescending(thread => thread.LatestActivity)
        .ThenBy(thread => thread.Key, StringComparer.Ordinal);

    private static string JobsFingerprint(IReadOnlyList<WorkItemProgress> jobs) => string.Join("|", jobs
        .Where(item => item.Kind.IsAnyOf(MailJobKinds.SyncInbox, MailJobKinds.ClassifyMessages))
        .Select(item => $"{item.Id}:{item.Status}:{item.UpdatedAt.UtcTicks}"));

    private static string DigestFingerprint(IReadOnlyList<WorkItemProgress> jobs) => string.Join("|", jobs
        .Where(item => item.Kind == MailJobKinds.DigestMessages && item.Status == WorkItemStatus.Completed)
        .Select(item => $"{item.Id}:{item.UpdatedAt.UtcTicks}"));

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        Loading = true;
        try
        {
            var messages = await source.ListRecentAsync(_lifetime.Token);
            // A later reload supersedes this one.
            if (version == _loadVersion)
            {
                Messages = messages;
                Failed = false;
                await LoadDigestCardsAsync();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (failures.IsTransient(exception) || failures.IsSavedDataUnavailable(exception))
        {
            logger.LogWarning("Could not load recent conversations.");
            if (version == _loadVersion)
            {
                Failed = true;
            }
        }
        finally
        {
            if (version == _loadVersion)
            {
                Loading = false;
            }
        }
    }

    private async Task LoadDigestAsync()
    {
        var version = ++_digestVersion;
        try
        {
            var digest = await digestSource.ReadAsync(_lifetime.Token);
            if (version == _digestVersion)
            {
                Digest = digest;
                DigestFailed = false;
                DigestLoaded = true;
                _retryDigest = false;
                await LoadDigestCardsAsync();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (failures.IsTransient(exception) || failures.IsSavedDataUnavailable(exception))
        {
            logger.LogWarning("Could not load the Messages digest.");
            if (version == _digestVersion)
            {
                // Forget the completed jobs this load was for, so the next update tries again.
                _digestFingerprint = null;
                _retryDigest = true;
                // The last digest shown stays visible; only a first load reports the failure.
                DigestFailed = Digest is null;
            }
        }
    }

    /// <summary>
    /// Loads cards for digest threads that aren't in the recent list, so every summary and action item opens its
    /// conversation. A digest covers more threads than the list shows, and threads age out of the list's window.
    /// </summary>
    private async Task LoadDigestCardsAsync()
    {
        if (Messages is not { } messages || Digest is not { } digest)
        {
            return;
        }

        var listed = messages.Threads.Select(thread => thread.Key).ToHashSet(StringComparer.Ordinal);
        var missing = digest.Topics.SelectMany(topic => topic.Threads).Select(thread => thread.Key)
            .Concat(digest.ActionItems.Select(item => item.ThreadKey))
            .Where(key => !listed.Contains(key)).ToHashSet(StringComparer.Ordinal);
        if (missing.SetEquals(_digestCardKeys))
        {
            return;
        }

        var version = ++_digestCardsVersion;
        try
        {
            IReadOnlyList<PaneMessageThread> cards = missing.Count == 0 ? [] : await source.ReadThreadsAsync(missing, _lifetime.Token);
            if (version == _digestCardsVersion)
            {
                _digestCardKeys = missing;
                DigestCards = cards.Where(card => missing.Contains(card.Key) && !listed.Contains(card.Key)).ToArray();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (failures.IsTransient(exception) || failures.IsSavedDataUnavailable(exception))
        {
            // Summaries without a card show without a link; the next reload tries again.
            logger.LogWarning("Could not load conversations for the Messages digest.");
        }
    }

    public void Dispose()
    {
        CancelThreadRead();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
