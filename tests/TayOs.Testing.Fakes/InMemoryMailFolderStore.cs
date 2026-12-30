using TayOs.Mail;
using TayOs.Models;

namespace TayOs.Testing.Fakes;

/// <summary>An owner-bound store for watched and Sent sync outcomes.</summary>
public sealed class InMemoryMailFolderStore(Guid ownerId) : IMailFolderStore
{
    private readonly Dictionary<(string Alias, string Id), FolderCopy> _watched = [];
    private readonly Dictionary<(string Alias, string Id), FolderCopy> _sent = [];

    public Func<InboxWriteFence, InboxWriteResult> CheckFence { get; set; } = _ => InboxWriteResult.Saved;

    public IReadOnlyList<MailFolderMessage> Messages(string alias, string folderId, bool sent = false) =>
        (sent ? _sent : _watched).TryGetValue((alias, folderId), out var copy) ? copy.Messages.Values.ToArray() : [];

    public string? SentError(string alias, string folderId) => _sent.GetValueOrDefault((alias, folderId))?.Error;

    public Task<IReadOnlyList<WatchedMailFolder>> GetWatchedAsync(string alias, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<WatchedMailFolder>>([.. _watched.Where(pair => pair.Key.Alias == alias)
            .Select(pair => new WatchedMailFolder(pair.Key.Id, pair.Value.Name, pair.Value.Status, null, pair.Value.Error))]);
    }

    public Task<IReadOnlyList<WatchedFolderCursor>> GetCursorsAsync(string alias, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<WatchedFolderCursor>>([.. _watched.Where(pair => pair.Key.Alias == alias)
            .Select(pair => new WatchedFolderCursor(pair.Key.Id, pair.Value.WatchId, pair.Value.Cursor))]);
    }

    public Task<bool> WatchAsync(string alias, MailFolder folder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _watched.TryAdd((alias, folder.Id), new(folder.DisplayName));
        return Task.FromResult(true);
    }

    public Task<bool> UnwatchAsync(string alias, string folderId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _watched.Remove((alias, folderId));
        return Task.FromResult(true);
    }

    public Task<MailFolderApplyResult> ApplyAsync(string alias, string folderId, Guid watchId, MailFolderSyncBatch batch,
        InboxWriteFence fence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = Fence(fence);
        if (result != InboxWriteResult.Saved)
            return Task.FromResult(new MailFolderApplyResult(result));
        if (!_watched.TryGetValue((alias, folderId), out var copy) || copy.WatchId != watchId)
            return Task.FromResult(new MailFolderApplyResult(result, Unwatched: true));
        var (added, updated, removed) = copy.Apply(batch);
        return Task.FromResult(new MailFolderApplyResult(result, Added: added, Updated: updated, Removed: removed));
    }

    public Task<InboxWriteResult> CompleteHandoffsAsync(string alias, InboxWriteFence fence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Fence(fence));
    }

    public Task<bool> RecordFailureAsync(string alias, string folderId, Guid watchId, InboxSyncStatus status, string error,
        InboxWriteFence fence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Fence(fence) != InboxWriteResult.Saved || !_watched.TryGetValue((alias, folderId), out var copy) || copy.WatchId != watchId)
            return Task.FromResult(false);
        copy.Fail(status, error);
        return Task.FromResult(true);
    }

    public Task<string?> GetSentCursorAsync(string alias, string folderId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_sent.GetValueOrDefault((alias, folderId))?.Cursor);
    }

    public Task<InboxWriteResult> ApplySentAsync(string alias, string folderId, MailFolderSyncBatch batch, InboxWriteFence fence,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = Fence(fence);
        if (result == InboxWriteResult.Saved)
            Sent(alias, folderId).Apply(batch);
        return Task.FromResult(result);
    }

    public Task<bool> RecordSentFailureAsync(string alias, string folderId, InboxSyncStatus status, string error,
        InboxWriteFence fence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Fence(fence) != InboxWriteResult.Saved)
            return Task.FromResult(false);
        Sent(alias, folderId).Fail(status, error);
        return Task.FromResult(true);
    }

    private InboxWriteResult Fence(InboxWriteFence fence) =>
        fence.OwnerId == ownerId ? CheckFence(fence) : InboxWriteResult.LeaseLost;

    private FolderCopy Sent(string alias, string folderId)
    {
        if (!_sent.TryGetValue((alias, folderId), out var copy))
            _sent.Add((alias, folderId), copy = new(folderId));
        return copy;
    }

    private sealed class FolderCopy(string name)
    {
        public string Name { get; } = name;
        public Guid WatchId { get; } = Guid.NewGuid();
        public Dictionary<string, MailFolderMessage> Messages { get; } = new(StringComparer.Ordinal);
        public string? Cursor { get; private set; }
        public string? Error { get; private set; }
        public InboxSyncStatus Status { get; private set; }

        public (int Added, int Updated, int Removed) Apply(MailFolderSyncBatch batch)
        {
            var upserts = batch.Upserts.Select(message => message.Message.Id).ToHashSet(StringComparer.Ordinal);
            var deleted = batch.IsFullSnapshot ? Messages.Keys.Where(id => !upserts.Contains(id)).ToArray() : batch.Removed;
            var removed = deleted.Count(Messages.Remove);
            var added = 0;
            var updated = 0;
            foreach (var message in batch.Upserts)
            {
                if (!Messages.TryGetValue(message.Message.Id, out var old))
                    added++;
                else if (old != message)
                    updated++;
                Messages[message.Message.Id] = message;
            }
            Cursor = batch.Cursor;
            Status = InboxSyncStatus.Succeeded;
            Error = null;
            return (added, updated, removed);
        }

        public void Fail(InboxSyncStatus status, string error)
        {
            Status = status;
            Error = error;
        }
    }
}
