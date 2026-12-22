using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Components.Panes.Layout;
using TayOs.Mail;

namespace TayOs.Components.Panes.Accounts;

public partial class AccountFolders
{
    [Parameter, EditorRequired] public string Alias { get; set; } = "";

    [Inject] private IMailFolderSelection Selection { get; set; } = default!;
    [Inject] private IAccountFolderAncestors Ancestors { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<AccountFolders> Logger { get; set; } = default!;

    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _updates = new(1);
    private readonly Dictionary<string, IReadOnlyList<MailFolderEntry>> _children = new(StringComparer.Ordinal);
    private readonly HashSet<string> _watched = new(StringComparer.Ordinal);
    private IReadOnlyList<MailFolderEntry>? _roots;
    private IReadOnlyList<PaneTreeNode>? _nodes;
    private bool _hasSummary;
    private bool _loadingTree;
    private string? _summaryError;
    private string? _treeError;
    private string? _saveError;

    private string Summary => !_hasSummary ? _summaryError is null ? "Loading selection..." : "Selection unavailable"
        : _watched.Count switch { 0 => "Inbox only", 1 => "Inbox + 1 folder", var count => $"Inbox + {count} folders" };

    protected override Task OnInitializedAsync()
    {
        Watch(MailChangeTopics.Folders(Alias), ReloadWatchedAsync);
        return ReloadWatchedAsync();
    }

    private Task OnExpandedAsync(bool expanded) =>
        expanded && _roots is null && _treeError is null ? LoadTreeAsync() : Task.CompletedTask;

    private Task ReloadWatchedAsync() => UpdateAsync(async ct =>
    {
        IReadOnlyList<WatchedMailFolder> watched;
        try
        {
            watched = await Selection.GetWatchedAsync(Alias, ct);
            ct.ThrowIfCancellationRequested();
            _hasSummary = true;
            _summaryError = null;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Logger.LogWarning("Could not read watched folders ({FailureType}).", ex.GetType().Name);
            _summaryError = "Couldn't load the saved folder selection.";
            return;
        }

        var keys = watched.Select(folder => folder.Id).ToHashSet(StringComparer.Ordinal);
        if (!_watched.SetEquals(keys))
        {
            _watched.Clear();
            _watched.UnionWith(keys);
            if (_roots is not null)
                await RevealWatchedAsync(ct);
        }
    });

    private Task LoadTreeAsync() => UpdateAsync(async ct =>
    {
        _loadingTree = true;
        _treeError = null;
        StateHasChanged();
        try
        {
            _roots = await Selection.ListAsync(Alias, null, ct);
            ct.ThrowIfCancellationRequested();
            if (_roots is null)
            {
                _nodes = null;
                _treeError = "Folders aren't available for this account.";
                return;
            }
            await RevealWatchedAsync(ct);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            LogTreeFailure(ex);
        }
        finally
        {
            _loadingTree = false;
        }
    });

    private async Task RevealWatchedAsync(CancellationToken ct)
    {
        if (_roots is not { } roots)
            return;

        try
        {
            var rootIds = roots.Select(entry => entry.Folder.Id).ToHashSet(StringComparer.Ordinal);
            if (_hasSummary && !_watched.IsSubsetOf(rootIds))
            {
                var branches = await Ancestors.FindAsync(Alias, _watched, rootIds, ct);
                foreach (var id in branches)
                    await ReadChildrenAsync(id, ct);
            }
            _treeError = null;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            LogTreeFailure(ex);
        }

        ct.ThrowIfCancellationRequested();
        _nodes = roots.Select(CreateNode).ToArray();
    }

    private async Task<IReadOnlyList<PaneTreeNode>> LoadChildrenAsync(PaneTreeNode node, CancellationToken ct) =>
        (await ReadChildrenAsync(node.Key, ct)).Select(CreateNode).ToArray();

    private async Task<IReadOnlyList<MailFolderEntry>> ReadChildrenAsync(string id, CancellationToken ct)
    {
        if (_children.TryGetValue(id, out var saved))
            return saved;

        var entries = await Selection.ListAsync(Alias, id, ct)
            ?? throw new AccountProviderException(AccountProviderFailure.NotFound);
        ct.ThrowIfCancellationRequested();
        _children[id] = entries;
        return entries;
    }

    private PaneTreeNode CreateNode(MailFolderEntry entry)
    {
        var folder = entry.Folder;
        return new(folder.Id, folder.DisplayName)
        {
            Checkable = true,
            LockedChecked = folder.IsInbox,
            DisabledReason = folder.IsInbox ? "Inbox is always watched." : folder.CannotWatchReason,
            Count = folder.UnreadCount ?? folder.TotalCount,
            HasUnloadedChildren = folder.HasChildren,
            Children = _children.TryGetValue(folder.Id, out var children)
                ? children.Select(CreateNode).ToArray()
                : null
        };
    }

    private Task SetWatchedAsync(PaneTreeCheckChange change) => UpdateAsync(async ct =>
    {
        if (!_hasSummary || _summaryError is not null)
        {
            _saveError = "Reload the saved selection before changing watched folders.";
            return;
        }
        if (_watched.Contains(change.Key) == change.Checked)
            return;

        _saveError = null;
        try
        {
            var result = await Selection.SetWatchedAsync(Alias, change.Key, change.Checked, ct);
            ct.ThrowIfCancellationRequested();
            if (result == MailFolderWatchResult.Saved)
            {
                if (change.Checked) _watched.Add(change.Key);
                else _watched.Remove(change.Key);
            }
            else
            {
                _saveError = result switch
                {
                    MailFolderWatchResult.AccountNotFound or MailFolderWatchResult.MailReadRequired =>
                        "Mail read access is no longer available for this account.",
                    MailFolderWatchResult.FolderNotFound => "This folder is no longer available.",
                    _ => "This folder can't be watched."
                };
            }
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Logger.LogWarning("Could not save the folder selection ({FailureType}).", ex.GetType().Name);
            _saveError = ex is AccountProviderException { Failure: AccountProviderFailure.ReconnectRequired }
                ? "Reconnect this account before changing its watched folders."
                : "Couldn't save the folder selection. Try again.";
        }
    });

    private async Task UpdateAsync(Func<CancellationToken, Task> update)
    {
        var ct = _lifetime.Token;
        try
        {
            await _updates.WaitAsync(ct);
            try { await update(ct); }
            finally { _updates.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private bool IsExpected(Exception ex) => ex is AccountProviderException
        || Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex);

    private void LogTreeFailure(Exception ex)
    {
        Logger.LogWarning("Could not load the folder tree ({FailureType}).", ex.GetType().Name);
        _treeError = ex is AccountProviderException { Failure: AccountProviderFailure.ReconnectRequired }
            ? "Reconnect this account to list its folders."
            : "Couldn't load all mail folders.";
    }

    protected override void Dispose(bool disposing)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
