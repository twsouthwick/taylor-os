using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Components.Panes.Layout;
using TayOs.Mail;

namespace TayOs.Components.Panes.Accounts;

public partial class AccountFolders
{
    [Parameter, EditorRequired] public string Alias { get; set; } = "";

    private IMailFolderSelection Selection => RequireUserFeature<IUserMail>().FolderSelection;
    private IAccountFolderTree Tree => RequireUserFeature<IAccountFolderTree>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<AccountFolders> Logger { get; set; } = default!;

    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _updates = new(1);
    private readonly Dictionary<string, IReadOnlyList<MailFolder>> _children = new(StringComparer.Ordinal);
    private readonly HashSet<string> _watched = new(StringComparer.Ordinal);
    private IReadOnlyList<WatchedMailFolder> _saved = [];
    private IReadOnlyList<WatchedMailFolder> _unlisted = [];
    private IReadOnlyList<MailFolder>? _roots;
    private IReadOnlyList<PaneTreeNode>? _nodes;
    private bool _hasSummary;
    private bool _loadingTree;
    private bool _hasSnapshot;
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
        _saved = watched;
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
            var snapshot = await Tree.ListSnapshotAsync(Alias, ct);
            var roots = snapshot is null
                ? await ReadFoldersAsync(null, ct)
                : snapshot.Where(folder => folder.ParentId is null).ToArray();
            ct.ThrowIfCancellationRequested();
            _roots = roots;
            _hasSnapshot = snapshot is not null;
            if (snapshot is not null)
            {
                _children.Clear();
                foreach (var branch in snapshot.Where(folder => folder.ParentId is not null).GroupBy(folder => folder.ParentId!))
                    _children.Add(branch.Key, branch.ToArray());
            }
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
            if (!_hasSnapshot)
            {
                var loaded = LoadedIds(roots);
                var unknown = _watched.Where(id => !loaded.Contains(id)).ToHashSet(StringComparer.Ordinal);
                if (unknown.Count > 0)
                {
                    var rootIds = roots.Select(folder => folder.Id).ToHashSet(StringComparer.Ordinal);
                    var branches = await Tree.FindAncestorsAsync(Alias, unknown, rootIds, ct);
                    foreach (var id in branches)
                        await ReadChildrenAsync(id, ct);
                }
            }
            _treeError = null;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            LogTreeFailure(ex);
        }

        ct.ThrowIfCancellationRequested();
        _nodes = roots.Select(CreateNode).ToArray();
        var visible = LoadedIds(roots);
        _unlisted = _saved.Where(folder => _watched.Contains(folder.Id) && !visible.Contains(folder.Id)).ToArray();
    }

    private HashSet<string> LoadedIds(IReadOnlyList<MailFolder> roots)
    {
        HashSet<string> loaded = new(StringComparer.Ordinal);
        Add(roots);
        return loaded;

        void Add(IReadOnlyList<MailFolder> folders)
        {
            foreach (var folder in folders)
            {
                if (loaded.Add(folder.Id) && _children.TryGetValue(folder.Id, out var children))
                    Add(children);
            }
        }
    }

    private async Task<IReadOnlyList<PaneTreeNode>> LoadChildrenAsync(PaneTreeNode node, CancellationToken ct)
    {
        var children = await ReadChildrenAsync(node.Key, ct);
        if (_unlisted.Count > 0)
        {
            var loaded = LoadedIds(children);
            var stillUnlisted = _unlisted.Where(folder => !loaded.Contains(folder.Id)).ToArray();
            if (stillUnlisted.Length != _unlisted.Count)
            {
                _unlisted = stillUnlisted;
                StateHasChanged();
            }
        }
        return children.Select(CreateNode).ToArray();
    }

    private async Task<IReadOnlyList<MailFolder>?> ReadFoldersAsync(string? id, CancellationToken ct) =>
        (await Selection.ListAsync(Alias, id, ct))?.Select(entry => entry.Folder).ToArray();

    private async Task<IReadOnlyList<MailFolder>> ReadChildrenAsync(string id, CancellationToken ct)
    {
        if (_children.TryGetValue(id, out var saved))
            return saved;

        var entries = await ReadFoldersAsync(id, ct)
            ?? throw new AccountProviderException(AccountProviderFailure.NotFound);
        ct.ThrowIfCancellationRequested();
        _children[id] = entries;
        return entries;
    }

    private PaneTreeNode CreateNode(MailFolder folder)
    {
        return new(folder.Id, folder.DisplayName)
        {
            Checkable = true,
            LockedChecked = folder.IsInbox,
            DisabledReason = folder.IsInbox ? "Inbox is always watched." : folder.CannotWatchReason,
            Count = folder.UnreadCount ?? folder.TotalCount,
            HasUnloadedChildren = !_hasSnapshot && folder.HasChildren,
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
                else
                {
                    _watched.Remove(change.Key);
                    _unlisted = _unlisted.Where(folder => folder.Id != change.Key).ToArray();
                }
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
