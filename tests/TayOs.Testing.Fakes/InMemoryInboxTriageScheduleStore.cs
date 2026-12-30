using TayOs.Mail;

namespace TayOs.Testing.Fakes;

/// <summary>Lists the mailboxes a test marks due for automatic triage, without evaluating consent, syncs or jobs.</summary>
public sealed class InMemoryInboxTriageScheduleStore : IInboxTriageScheduleStore
{
    private readonly Lock _gate = new();
    private readonly List<DueInboxTriage> _due = [];

    public void Add(Guid ownerId, string alias)
    {
        lock (_gate)
            _due.Add(new(ownerId, alias));
    }

    public Task<IReadOnlyList<DueInboxTriage>> ReadDueAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<DueInboxTriage>>(_due.ToArray());
    }
}
