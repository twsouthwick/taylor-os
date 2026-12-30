using TayOs.Mail;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One mailbox's automatic triage sweep for testing a triage run's decisions, not the database fences behind them.
/// Add the conversations the sweep reads, revoke the attempt to simulate a consent or grant change, and read back what
/// each step saved.
/// </summary>
public sealed class InMemoryInboxTriageRunStore(Guid grant, Guid consent) : IInboxTriageRunStore
{
    private readonly Queue<TriageThread> _pending = new();
    private readonly Dictionary<string, SavedTriage> _saved = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _errors = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private Guid? _sweep;

    /// <summary>The grant revision the sweep's consent was given for.</summary>
    public Guid Grant { get; set; } = grant;

    /// <summary>When set, every later begin, check or save is refused as superseded.</summary>
    public bool Revoked { get; set; }

    /// <summary>The number of times the run rechecked its attempt, including each save.</summary>
    public int Checks { get; private set; }

    /// <summary>True once the run saved the step that completes the sweep.</summary>
    public bool Completed { get; private set; }

    public IReadOnlyDictionary<string, SavedTriage> Saved
    {
        get
        {
            lock (_gate)
                return new Dictionary<string, SavedTriage>(_saved, StringComparer.Ordinal);
        }
    }

    /// <summary>The error saved for each conversation key that was not updated.</summary>
    public IReadOnlyDictionary<string, string> Errors
    {
        get
        {
            lock (_gate)
                return new Dictionary<string, string>(_errors, StringComparer.Ordinal);
        }
    }

    public void Add(TriageThread thread)
    {
        lock (_gate)
        {
            _pending.Enqueue(thread);
            Completed = false;
        }
    }

    public Task<TriageAttempt?> BeginAsync(InboxTriageLease lease, string alias, Guid consent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            Check(consent);
            if (_pending.Count == 0 && _sweep is null) return Task.FromResult<TriageAttempt?>(null);
            _sweep ??= Guid.NewGuid();
            return Task.FromResult<TriageAttempt?>(new(Grant, consent, _sweep.Value));
        }
    }

    public Task CheckAsync(InboxTriageLease lease, string alias, TriageAttempt attempt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            Check(attempt);
        return Task.CompletedTask;
    }

    public Task<TriageThread?> ReadNextAsync(string alias, TriageAttempt attempt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (Revoked || attempt.Sweep != _sweep) throw new InboxTriageSupersededException();
            return Task.FromResult(_pending.TryPeek(out var thread) ? thread : null);
        }
    }

    public Task SaveStepAsync(InboxTriageLease lease, string alias, TriageAttempt attempt, TriageThread? thread,
        IReadOnlyDictionary<string, SavedTriage>? results, string? error, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            Check(attempt);
            if (thread is null)
            {
                _sweep = null;
                Completed = true;
                return Task.CompletedTask;
            }
            if (!_pending.TryPeek(out var next) || next.Key != thread.Key)
                throw new InboxTriageChangedException();
            _pending.Dequeue();
            if (results is not null)
            {
                foreach (var target in thread.Targets)
                    _saved[target.Id] = results[target.Id];
            }
            else if (error is not null)
            {
                _errors[thread.Key] = error;
            }
        }
        return Task.CompletedTask;
    }

    private void Check(TriageAttempt attempt)
    {
        Check(attempt.Consent);
        if (attempt.Grant != Grant || attempt.Sweep != _sweep) throw new InboxTriageSupersededException();
    }

    private void Check(Guid attemptConsent)
    {
        Checks++;
        if (Revoked || attemptConsent != consent) throw new InboxTriageSupersededException();
    }
}
