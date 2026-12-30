using System.Text.Json;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TayOs.Testing.Fakes;

namespace TayOs.Tests.Unit;

/// <summary>
/// One owner's job queue for Agents unit tests. It admits each request with the module's registered admission policy,
/// keeps the job as an <see cref="AgentRunRecord"/> with the decision's protected input, and runs it with the kind's
/// registered handler when a test calls <see cref="RunAsync"/>.
/// </summary>
internal sealed class AgentJobs(InMemoryAgentRunRecordStore records, TimeProvider time) : IAgentOrchestratorService
{
    private readonly Dictionary<Guid, string?> _payloads = [];
    private readonly DbContextOptions _options = new DbContextOptionsBuilder()
        .UseInMemoryDatabase($"agent-jobs-{Guid.NewGuid():N}")
        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options;
    private TayOsTestHost.OpenedUser? _user;
    private long _sequence;

    /// <summary>Every request the owner queued, including rejected ones.</summary>
    public List<TabWorkRequest> Requests { get; } = [];

    /// <summary>An admission error to throw for a request instead of admitting it, or null to admit it.</summary>
    public Func<TabWorkRequest, Exception?>? Reject { get; set; }

    /// <summary>
    /// Whether the module's admission policy admits each request. A cron run's admission checks its schedule in the owner
    /// transaction, which PostgreSQL tests cover, so schedule dispatch tests queue without it.
    /// </summary>
    public bool Admit { get; set; } = true;

    public TayOsTestHost.OpenedUser User
    {
        get => _user ?? throw new InvalidOperationException("Bind the queue to its user first.");
        set => _user = value;
    }

    public async Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Requests.Add(request);
        if (Reject?.Invoke(request) is { } rejected)
        {
            throw rejected;
        }
        var decision = new JobAdmissionDecision(null) { ProtectedInput = request.Detail };
        if (Admit && User.Services.GetServices<IJobAdmissionPolicy>().SingleOrDefault(policy => policy.Kind == request.Kind) is { } admission)
        {
            await using var db = new OwnerContext(_options, User.Id);
            decision = await admission.AdmitAsync(User, request, db, ct);
        }
        var now = time.GetUtcNow();
        var job = new AgentRunRecord(Guid.NewGuid(), request.Kind, Interlocked.Increment(ref _sequence), WorkItemStatus.Queued, 0,
            "Queued.", now, now) { InputJson = decision.ProtectedInput };
        _payloads[job.Id] = decision.Payload ?? Registration(request.Kind).CreatePayload(request);
        records.Save(User.Id, job);
        return Progress(job);
    }

    /// <summary>The dispatch payload saved for a queued job.</summary>
    public string? Payload(Guid id) => _payloads[id];

    /// <summary>Runs one attempt of a queued job and records its outcome as the job worker would.</summary>
    public async Task<AgentRunRecord> RunAsync(Guid id, CancellationToken ct = default)
    {
        var job = records.Get(User.Id, id) ?? throw new InvalidOperationException("The job wasn't queued.");
        var attempt = job.Attempts + 1;
        var running = job with { Status = WorkItemStatus.Running, Attempts = attempt, StartedAt = time.GetUtcNow(), UpdatedAt = time.GetUtcNow() };
        records.Save(User.Id, running);
        var payload = _payloads[id] ?? throw new InvalidOperationException("The job has no payload.");
        var context = new Attempt(User, job.Kind, id, attempt);
        try
        {
            var outcome = await Registration(job.Kind).RunAsync(User.Services, payload, context, ct);
            return Finish(running with { Status = WorkItemStatus.Completed, Message = outcome.Message },
                JsonSerializer.Serialize(outcome.Result));
        }
        catch (JobFailedException failed)
        {
            return Finish(running with { Status = WorkItemStatus.Failed, Message = failed.UserMessage ?? "", Error = failed.ErrorCode }, null);
        }
    }

    public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Read runs through the Agents history.");

    public async Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default) =>
        Guid.TryParse(workItemId, out var id) && await records.FindAsync(User, id, [AgentJobKinds.Run, AgentJobKinds.ReviewDefinition],
            cancellationToken) is { } job ? Progress(job) : null;

    public Task<bool> CancelAsync(string workItemId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(workItemId, out var id) || records.Get(User.Id, id) is not { Status: WorkItemStatus.Queued } job)
        {
            return Task.FromResult(false);
        }
        records.Save(User.Id, job with { Status = WorkItemStatus.Cancelled, Message = "Cancelled.", CompletedAt = time.GetUtcNow() });
        return Task.FromResult(true);
    }

    public Task<WorkItemProgress?> RetryAsync(string workItemId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("PostgreSQL tests cover retries.");

    private AgentRunRecord Finish(AgentRunRecord job, string? resultJson)
    {
        var finished = job with { CompletedAt = time.GetUtcNow(), UpdatedAt = time.GetUtcNow() };
        records.Save(User.Id, finished, resultJson);
        return finished;
    }

    private JobRegistration Registration(JobKind kind) =>
        User.Services.GetServices<JobRegistration>().Single(registration => registration.Kind == kind);

    private static WorkItemProgress Progress(AgentRunRecord job) =>
        new(job.Id.ToString(), "agents", "Agent run", job.Status, job.Status == WorkItemStatus.Completed ? 100 : 0, job.Message,
            job.UpdatedAt, [], [], job.Kind, job.ConnectionAlias, job.CancelRequested) { ErrorCode = job.Error };

    private sealed class Attempt(ITayOsUser user, JobKind kind, Guid jobId, int attempt)
        : JobContext(new(jobId, Guid.NewGuid(), kind, attempt, null, new(user.Id, jobId, Guid.NewGuid())),
            user, JobConnection.None, 0, 0, null)
    {
        private JobResult? _partial;

        public override JobResult? PartialResult => _partial;

        protected override Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken)
        {
            _partial = partialResult;
            return Task.FromResult(true);
        }
    }

    private sealed class OwnerContext : TayOsDbContextBase
    {
        public OwnerContext(DbContextOptions options, Guid owner) : base(options) => BindOwner(owner);

        protected override void ConfigurePlatform(ModelBuilder modelBuilder) { }

        public override Task LockOwnerAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
