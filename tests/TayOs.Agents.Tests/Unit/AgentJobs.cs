using System.Text.Json;
using System.Text.Json.Nodes;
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
    private readonly Dictionary<Guid, JobResult> _partials = [];
    private readonly string _database = $"agent-jobs-{Guid.NewGuid():N}";
    private TayOsTestHost.OpenedUser? _user;
    private long _sequence;

    /// <summary>Every request the owner queued, including rejected ones.</summary>
    public List<TabWorkRequest> Requests { get; } = [];

    /// <summary>The ID of every job the queue admitted, in order.</summary>
    public List<Guid> Queued { get; } = [];

    /// <summary>An admission error to throw for a request instead of admitting it, or null to admit it.</summary>
    public Func<TabWorkRequest, Exception?>? Reject { get; set; }

    /// <summary>
    /// Whether the module's admission policy admits each request. A cron run's admission checks its schedule in the owner
    /// transaction, which PostgreSQL tests cover, so schedule dispatch tests queue without it.
    /// </summary>
    public bool Admit { get; set; } = true;

    /// <summary>Every partial result a running job checkpointed, in order.</summary>
    public List<JobResult> Checkpoints { get; } = [];

    /// <summary>Whether checkpoints are saved. A rejected checkpoint means the worker lost the job's lease.</summary>
    public bool AcceptCheckpoints { get; set; } = true;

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
            // The owner's database holds the module's registered model but none of its rows; saved agents live in the fakes.
            var options = new DbContextOptionsBuilder()
                .UseInMemoryDatabase(_database)
                .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .UseModelPlugins(User.Services.GetServices<IDbModelBuilderPlugin>())
                .Options;
            await using var db = new OwnerContext(options, User.Id);
            decision = await admission.AdmitAsync(User, request, db, ct);
        }
        var now = time.GetUtcNow();
        var job = new AgentRunRecord(Guid.NewGuid(), request.Kind, Interlocked.Increment(ref _sequence), WorkItemStatus.Queued, 0,
            "Queued.", now, now) { InputJson = decision.ProtectedInput };
        _payloads[job.Id] = decision.Payload ?? Registration(request.Kind).CreatePayload(request);
        records.Save(User.Id, job);
        Queued.Add(job.Id);
        return Progress(job);
    }

    /// <summary>The dispatch payload saved for a queued job.</summary>
    public string? Payload(Guid id) => _payloads[id];

    /// <summary>Replaces the protected input saved for a queued job, as a tampered or stale saved job would read.</summary>
    public void EditInput(Guid id, Action<JsonObject> edit)
    {
        var job = records.Get(User.Id, id) ?? throw new InvalidOperationException("The job wasn't queued.");
        var input = JsonNode.Parse(job.InputJson ?? throw new InvalidOperationException("The job has no input."))!.AsObject();
        edit(input);
        records.Save(User.Id, job with { InputJson = input.ToJsonString() });
    }

    /// <summary>Runs one attempt of a queued job and records its outcome as the job worker would.</summary>
    public async Task<AgentRunRecord> RunAsync(Guid id, CancellationToken ct = default)
    {
        var job = records.Get(User.Id, id) ?? throw new InvalidOperationException("The job wasn't queued.");
        var attempt = job.Attempts + 1;
        var running = job with { Status = WorkItemStatus.Running, Attempts = attempt, StartedAt = time.GetUtcNow(), UpdatedAt = time.GetUtcNow() };
        records.Save(User.Id, running);
        var payload = _payloads[id] ?? throw new InvalidOperationException("The job has no payload.");
        var context = new Attempt(this, User, job.Kind, id, attempt);
        try
        {
            var outcome = await Registration(job.Kind).RunAsync(User.Services.GetRequiredService<IJobHandlerResolver>(),
                payload, context, ct);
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

    public async Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(workItemId, out var id)
            || await records.FindAsync(User, id, [AgentJobKinds.Run, AgentJobKinds.ReviewDefinition], cancellationToken) is not { } job)
        {
            return null;
        }
        // The worker shows a running or failed job's progress through its kind's projection of the last checkpoint.
        return Registration(job.Kind).Progress is { } project && _payloads.GetValueOrDefault(id) is { } payload
            ? project(Progress(job), payload, _partials.GetValueOrDefault(id))
            : Progress(job);
    }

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

    private sealed class Attempt(AgentJobs jobs, ITayOsUser user, JobKind kind, Guid jobId, int attempt)
        : JobContext(new(jobId, Guid.NewGuid(), kind, attempt, null, new(user.Id, jobId, Guid.NewGuid())),
            user, JobConnection.None, 0, 0, null)
    {
        public override JobResult? PartialResult => jobs._partials.GetValueOrDefault(jobId);

        protected override Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken)
        {
            lock (jobs._partials)
            {
                if (!jobs.AcceptCheckpoints)
                {
                    return Task.FromResult(false);
                }
                jobs._partials[jobId] = partialResult;
                jobs.Checkpoints.Add(partialResult);
            }
            return Task.FromResult(true);
        }
    }

    private sealed class OwnerContext : TayOsDbContextBase
    {
        public OwnerContext(DbContextOptions options, Guid owner) : base(options) => BindOwner(owner);

        protected override void ConfigurePlatform(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Owner>().ToTable(PlatformTables.Owners).HasKey(owner => owner.Id);
            MapPlatformTables(modelBuilder);
        }

        public override Task LockOwnerAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Owner
    {
        public Guid Id { get; set; }
    }
}
