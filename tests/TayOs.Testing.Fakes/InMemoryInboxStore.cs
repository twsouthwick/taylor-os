using TayOs.Mail;
using TayOs.Models;

namespace TayOs.Testing.Fakes;

/// <summary>An owner-bound Inbox copy for testing sync decisions, not database transactions.</summary>
public sealed class InMemoryInboxStore(Guid ownerId) : IInboxStore
{
    private readonly Dictionary<string, Dictionary<string, InboxMessage>> _messages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _cursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (InboxSyncStatus Status, string Error)> _failures = new(StringComparer.Ordinal);
    private readonly HashSet<(string Alias, string Id)> _handled = [];

    public (Guid? Consent, bool NeedsSnapshot) Consent { get; set; }
    public Func<InboxQuery, InboxOverview>? ReadOverview { get; set; }
    public Func<InboxWriteFence, InboxWriteResult> CheckFence { get; set; } = _ => InboxWriteResult.Saved;
    public InboxSyncBatch? LastBatch { get; private set; }
    public IReadOnlyDictionary<string, (InboxSyncStatus Status, string Error)> Failures => _failures;

    public IReadOnlyList<InboxMessage> Messages(string alias) =>
        _messages.TryGetValue(alias, out var messages) ? messages.Values.ToArray() : [];

    public Task<InboxOverview> GetOverviewAsync(InboxQuery query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ReadOverview?.Invoke(query)
            ?? throw new InvalidOperationException("Configure an overview for this fake; it does not run database projections."));
    }

    public Task<bool> SetHandledAsync(string alias, string messageId, bool handled, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_messages.TryGetValue(alias, out var messages) || !messages.ContainsKey(messageId))
            return Task.FromResult(false);
        if (handled)
            _handled.Add((alias, messageId));
        else
            _handled.Remove((alias, messageId));
        return Task.FromResult(true);
    }

    public bool IsHandled(string alias, string id) => _handled.Contains((alias, id));

    public Task<(Guid? Consent, bool NeedsSnapshot)> SyncConsentAsync(string alias, Guid grant, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Consent);
    }

    public Task<string?> GetCursorAsync(string alias, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_cursors.GetValueOrDefault(alias));
    }

    public Task<InboxApplyResult> ApplyAsync(string alias, InboxSyncBatch batch, InboxWriteFence fence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = Fence(fence);
        if (result != InboxWriteResult.Saved)
            return Task.FromResult(new InboxApplyResult(result));
        if (!_messages.TryGetValue(alias, out var messages))
            _messages.Add(alias, messages = new(StringComparer.Ordinal));

        var upserts = batch.Upserts.Select(message => message.Id).ToHashSet(StringComparer.Ordinal);
        var deleted = batch.IsFullSnapshot ? messages.Keys.Where(id => !upserts.Contains(id)).ToArray() : batch.Removed;
        var removed = 0;
        var added = 0;
        var updated = 0;
        foreach (var id in deleted)
        {
            if (messages.Remove(id))
                removed++;
            _handled.Remove((alias, id));
        }
        foreach (var message in batch.Upserts)
        {
            if (!messages.TryGetValue(message.Id, out var old))
                added++;
            else if (old != message)
                updated++;
            messages[message.Id] = message;
        }

        LastBatch = batch;
        _cursors[alias] = batch.Cursor;
        _failures.Remove(alias);
        return Task.FromResult(new InboxApplyResult(result, added, updated, removed));
    }

    public Task<bool> RecordFailureAsync(string alias, InboxSyncStatus status, string error, InboxWriteFence fence,
        CancellationToken ct, bool onlyIfCancelRequested = false)
    {
        ct.ThrowIfCancellationRequested();
        var result = Fence(fence);
        if (result is InboxWriteResult.ConnectionChanged or InboxWriteResult.LeaseLost
            || onlyIfCancelRequested && result != InboxWriteResult.CancelRequested)
            return Task.FromResult(false);
        _failures[alias] = (status, error);
        return Task.FromResult(true);
    }

    private InboxWriteResult Fence(InboxWriteFence fence) =>
        fence.OwnerId == ownerId ? CheckFence(fence) : InboxWriteResult.LeaseLost;
}
