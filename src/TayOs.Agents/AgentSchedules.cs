using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Agents;

/// <summary>The definition snapshot and hosted inference approval an owner saved when enabling a schedule.</summary>
internal sealed record AgentScheduleRun(AgentDefinitionSnapshot Definition, AgentRunAuthorization Authorization);

internal sealed record AgentScheduleSecrets(AgentRunToolSelection[] Sources, AgentScheduleRun? Run);

internal sealed record SavedAgentSchedule(Guid Id, int Revision, string AgentId, string? AgentVersion, string CronExpression,
    string TimeZoneId, bool Enabled, AgentRunToolSelection[] Sources, AgentScheduleRun? Run, DateTimeOffset? NextDueUtc,
    DateTimeOffset? LastDispatchedDueUtc, Guid? LastJobId, string? LastErrorCode, string? LastError);

/// <summary>
/// Owner-scoped cron schedules. Every change runs under the owner lock that queue admission also takes, so an edit,
/// pause, removal or archive is ordered against a dispatch: admission rejects any slot prepared for an earlier revision.
/// New and edited schedules are paused until the owner approves and enables them.
/// </summary>
internal sealed class AgentScheduleStore(ITayOsUser user, IDataProtectionProvider protection,
    IOwnerChangePublisher changes, TimeProvider time, ILogger<AgentScheduleStore> logger, BuiltInAgentCatalog builtIns)
{
    internal const string ChangedCode = "agent_schedule_changed";
    internal const string HandledCode = "agent_schedule_handled";
    internal const string OverlapCode = "agent_schedule_overlap";
    internal const string InvalidCode = "agent_schedule_invalid";

    public async Task<IReadOnlyList<SavedAgentSchedule>> ListAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var rows = await db.AgentSchedules.AsNoTracking().OrderBy(schedule => schedule.AgentId).ThenBy(schedule => schedule.Id)
            .ToListAsync(ct);
        return [.. rows.Select(Read)];
    }

    public async Task<SavedAgentSchedule?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await db.AgentSchedules.AsNoTracking().SingleOrDefaultAsync(schedule => schedule.Id == id, ct) is { } row
            ? Read(row) : null;
    }

    public async Task<SavedAgentSchedule> SaveAsync(Guid? id, int? expectedRevision, string agentId, string? agentVersion,
        AgentRunToolSelection[] sources, string cronExpression, string timeZoneId, CancellationToken ct)
    {
        var expression = cronExpression.Trim();
        var zone = timeZoneId.Trim();
        if (!CronSchedule.TryParse(expression, zone, out _, out var error))
        {
            throw new JobFailedException(InvalidCode, error!);
        }
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        AgentSchedule schedule;
        if (id is { } existing)
        {
            schedule = await FindLockedAsync(db, existing, expectedRevision, ct);
        }
        else
        {
            schedule = new AgentSchedule
            {
                Id = Guid.NewGuid(),
                OwnerId = db.RequiredOwnerId,
                AgentId = agentId,
                CronExpression = expression,
                TimeZoneId = zone,
                ProtectedConfiguration = ""
            };
            db.AgentSchedules.Add(schedule);
        }
        schedule.AgentId = agentId;
        schedule.AgentVersion = agentVersion;
        schedule.CronExpression = expression;
        schedule.TimeZoneId = zone;
        Pause(schedule, sources, null, null);
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(schedule.OwnerId, ChangeTopic.AgentSchedules);
        return Read(schedule);
    }

    public async Task<SavedAgentSchedule> EnableAsync(Guid id, int expectedRevision, AgentScheduleRun run, CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var schedule = await FindLockedAsync(locked.Db, id, expectedRevision, ct);
        if (schedule.AgentId != run.Definition.Id || (schedule.AgentVersion is { } version && version != run.Definition.Revision))
        {
            throw AgentRunToolBindings.NotAuthorized();
        }
        if (schedule.AgentId.StartsWith(SavedPrivateAgent.IdPrefix, StringComparison.Ordinal))
        {
            await PrivateAgentStore.RequireAvailableAsync(run.Definition, locked.Db, builtIns, ct);
            AgentSubagents.RequireExecutionAvailable(run.Definition);
        }
        var cron = Parse(schedule);
        var sources = Read(schedule).Sources;
        if (!run.Authorization.Matches(run.Definition.Tools) || run.Authorization.OwnerId != schedule.OwnerId)
        {
            throw AgentRunToolBindings.NotAuthorized();
        }
        schedule.Enabled = true;
        schedule.NextDueUtc = cron.Next(time.GetUtcNow())?.ToUniversalTime()
            ?? throw new JobFailedException(InvalidCode, "This schedule has no upcoming time.");
        schedule.LastErrorCode = schedule.LastError = null;
        schedule.Revision++;
        schedule.ProtectedConfiguration = Protect(schedule, new(sources, run));
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(schedule.OwnerId, ChangeTopic.AgentSchedules);
        return Read(schedule);
    }

    public async Task PauseAsync(Guid id, int expectedRevision, CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var schedule = await FindLockedAsync(locked.Db, id, expectedRevision, ct);
        Pause(schedule, Read(schedule).Sources, null, null);
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(schedule.OwnerId, ChangeTopic.AgentSchedules);
    }

    public async Task DeleteAsync(Guid id, int expectedRevision, CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var schedule = await FindLockedAsync(locked.Db, id, expectedRevision, ct);
        locked.Db.AgentSchedules.Remove(schedule);
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(schedule.OwnerId, ChangeTopic.AgentSchedules);
    }

    /// <summary>Marks a tick handled without a run, because the previous scheduled run is still active.</summary>
    public Task RecordSkippedAsync(AgentScheduleSlot slot, string message, CancellationToken ct) =>
        RecordAsync(slot, ct, schedule =>
        {
            if (schedule.NextDueUtc is { } next && next <= slot.DueUtc)
            {
                schedule.NextDueUtc = Parse(schedule).Next(slot.DueUtc)?.ToUniversalTime();
                schedule.LastDueUtc = slot.DueUtc;
                schedule.LastErrorCode = OverlapCode;
                schedule.LastError = message;
            }
        });

    /// <summary>Pauses the schedule with an actionable error. The owner re-approves when enabling it again.</summary>
    public Task RecordFailureAsync(AgentScheduleSlot slot, string code, string message, CancellationToken ct) =>
        RecordAsync(slot, ct, schedule =>
        {
            schedule.LastDueUtc = slot.DueUtc;
            Pause(schedule, TryRead(schedule)?.Sources ?? [], code, message);
        });

    private async Task RecordAsync(AgentScheduleSlot slot, CancellationToken ct, Action<AgentSchedule> update)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var schedule = await locked.Db.AgentSchedules.SingleOrDefaultAsync(row => row.Id == slot.ScheduleId, ct);
        if (schedule is not { Enabled: true } || schedule.Revision != slot.Revision)
        {
            return;
        }
        update(schedule);
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(schedule.OwnerId, ChangeTopic.AgentSchedules);
    }

    /// <summary>Checks a cron slot in the queue's owner transaction, before the run is admitted.</summary>
    internal static async Task AdmitAsync(TayOsDbContextBase db, AgentScheduleSlot? slot, IJobStateStore jobs, CancellationToken ct)
    {
        if (slot is null)
        {
            throw new JobFailedException("agent_schedule_required", "A scheduled run needs an enabled schedule.");
        }
        var schedule = await db.AgentSchedules.AsNoTracking().SingleOrDefaultAsync(row => row.Id == slot.ScheduleId, ct);
        if (schedule is not { Enabled: true, NextDueUtc: { } next } || schedule.Revision != slot.Revision)
        {
            throw new JobFailedException(ChangedCode, "The schedule changed, was paused or was removed before this run was queued.");
        }
        if (slot.DueUtc < next)
        {
            throw new JobFailedException(HandledCode, "This scheduled time was already handled.");
        }
        if (!CronSchedule.TryParse(schedule.CronExpression, schedule.TimeZoneId, out var cron, out _)
            || cron!.Previous(slot.DueUtc) != slot.DueUtc)
        {
            throw new JobFailedException(InvalidCode, "The schedule's cron expression or time zone is no longer valid. Edit the schedule.");
        }
        if (await IsLatestRunActiveAsync(db, schedule, jobs, ct))
        {
            throw new JobFailedException(OverlapCode, "Skipped a scheduled time because the previous scheduled run was still active.");
        }
    }

    /// <summary>
    /// Checks an explicit retry of a scheduled run in the queue's owner transaction. A retry keeps its original execution,
    /// so it becomes the schedule's latest run, which later ticks won't overlap; it is refused while that run is active.
    /// </summary>
    internal static async Task<bool> AdmitRetryAsync(TayOsDbContextBase db, AgentScheduleSlot slot, Guid executionId,
        IJobStateStore jobs, CancellationToken ct)
    {
        var schedule = await db.AgentSchedules.SingleOrDefaultAsync(row => row.Id == slot.ScheduleId, ct);
        if (schedule is null)
        {
            return true;
        }
        if (await IsLatestRunActiveAsync(db, schedule, jobs, ct))
        {
            return false;
        }
        schedule.LastJobId = executionId;
        return true;
    }

    // LastJobId is the execution of the schedule's latest run; explicit retries of it share that execution.
    private static Task<bool> IsLatestRunActiveAsync(TayOsDbContextBase db, AgentSchedule schedule, IJobStateStore jobs, CancellationToken ct) =>
        schedule.LastJobId is { } last
            ? jobs.Query(db).AnyAsync(job => job.ExecutionId == last
                && (job.Status == WorkItemStatus.Queued || job.Status == WorkItemStatus.Running), ct)
            : Task.FromResult(false);

    /// <summary>Records the queued run in the same transaction as the job, so a tick is dispatched at most once.</summary>
    internal static async Task RecordQueuedAsync(TayOsDbContextBase db, AgentScheduleSlot slot, Guid jobId, CancellationToken ct)
    {
        var schedule = await db.AgentSchedules.SingleAsync(row => row.Id == slot.ScheduleId, ct);
        // Missed ticks before the dispatched one are coalesced into it.
        schedule.NextDueUtc = Parse(schedule).Next(slot.DueUtc)?.ToUniversalTime();
        schedule.LastDueUtc = schedule.LastDispatchedDueUtc = slot.DueUtc;
        // A new run is its own execution, so its job ID is also its execution ID.
        schedule.LastJobId = jobId;
        schedule.LastErrorCode = schedule.LastError = null;
    }

    /// <summary>Pauses an archived agent's schedules in the archive's owner transaction.</summary>
    internal async Task<bool> DisableForAgentAsync(TayOsDbContextBase db, string agentId,
        IReadOnlySet<string> referencingAgents, CancellationToken ct)
    {
        var schedules = await db.AgentSchedules.Where(row => row.Enabled && row.AgentVersion == null).ToListAsync(ct);
        var paused = false;
        foreach (var schedule in schedules)
        {
            var directlyArchived = schedule.AgentId == agentId;
            if (!directlyArchived && !referencingAgents.Contains(schedule.AgentId)
                && TryRead(schedule)?.Run?.Definition.Descendants().Any(node => node.Definition.Id == agentId) != true)
            {
                continue;
            }
            schedule.Enabled = false;
            schedule.NextDueUtc = null;
            schedule.Revision++;
            schedule.LastErrorCode = directlyArchived ? "agent_definition_unavailable" : AgentSubagents.UnavailableCode;
            schedule.LastError = directlyArchived ? "Paused because the agent was archived."
                : "Paused because a pinned subagent was archived. Remove or replace its reference before enabling this schedule again.";
            paused = true;
        }
        return paused;
    }

    private void Pause(AgentSchedule schedule, AgentRunToolSelection[] sources, string? code, string? message)
    {
        schedule.Enabled = false;
        schedule.NextDueUtc = null;
        schedule.LastErrorCode = code;
        schedule.LastError = message;
        schedule.Revision++;
        schedule.ProtectedConfiguration = Protect(schedule, new(sources, null));
    }

    private static async Task<AgentSchedule> FindLockedAsync(TayOsDbContextBase db, Guid id, int? expectedRevision, CancellationToken ct)
    {
        var schedule = await db.AgentSchedules.SingleOrDefaultAsync(row => row.Id == id, ct)
            ?? throw new JobFailedException("agent_schedule_unavailable", "This schedule was removed.");
        return schedule.Revision == expectedRevision ? schedule : throw Stale();
    }

    private static CronSchedule Parse(AgentSchedule schedule) =>
        CronSchedule.TryParse(schedule.CronExpression, schedule.TimeZoneId, out var cron, out var error)
            ? cron! : throw new JobFailedException(InvalidCode, error!);

    private SavedAgentSchedule Read(AgentSchedule schedule)
    {
        // An unreadable row never dispatches; the owner can still see and remove it.
        var secrets = TryRead(schedule);
        return new(schedule.Id, schedule.Revision, schedule.AgentId, schedule.AgentVersion, schedule.CronExpression,
            schedule.TimeZoneId, schedule.Enabled, secrets?.Sources ?? [], schedule.Enabled ? secrets?.Run : null, schedule.NextDueUtc,
            schedule.LastDispatchedDueUtc, schedule.LastJobId, secrets is null ? "agent_schedule_unreadable" : schedule.LastErrorCode,
            secrets is null ? "This schedule's saved settings couldn't be read. Remove it and create it again." : schedule.LastError);
    }

    private AgentScheduleSecrets? TryRead(AgentSchedule schedule)
    {
        try
        {
            return JsonSerializer.Deserialize<AgentScheduleSecrets>(Protector(schedule).Unprotect(schedule.ProtectedConfiguration));
        }
        catch (Exception error) when (error is JsonException or CryptographicException)
        {
            logger.LogWarning("Could not read agent schedule {ScheduleId} ({ExceptionType}).", schedule.Id, error.GetType().Name);
            return null;
        }
    }

    private string Protect(AgentSchedule schedule, AgentScheduleSecrets secrets) =>
        Protector(schedule).Protect(JsonSerializer.Serialize(secrets));

    private IDataProtector Protector(AgentSchedule schedule) => protection.CreateProtector(
        "TaylorOS.AgentSchedule.v1", schedule.OwnerId.ToString("N"), schedule.Id.ToString("N"));

    internal static JobFailedException Stale() => new("agent_schedule_stale",
        "This schedule changed since you opened it. Refresh and review it before trying again.");
}

/// <summary>Queues one schedule's latest due tick through the same owner-scoped start path as manual runs.</summary>
internal sealed class AgentScheduleDispatcher(AgentScheduleStore schedules, AgentRunService runs,
    IOptionsMonitor<AgentRunOptions> options, TimeProvider time)
{
    public async Task<Guid?> DispatchAsync(Guid id, CancellationToken ct)
    {
        if (await schedules.FindAsync(id, ct) is not { Enabled: true, NextDueUtc: { } next } schedule)
        {
            return null;
        }
        if (schedule.Run is not { } run)
        {
            await schedules.RecordFailureAsync(new(id, schedule.Revision, next), "agent_schedule_unreadable",
                "Paused because this schedule's saved settings couldn't be read. Edit it and enable it again, or remove it.", ct);
            return null;
        }
        if (!CronSchedule.TryParse(schedule.CronExpression, schedule.TimeZoneId, out var cron, out var error))
        {
            await schedules.RecordFailureAsync(new(id, schedule.Revision, next), AgentScheduleStore.InvalidCode, Paused(error!), ct);
            return null;
        }
        // After downtime, only the latest due tick runs.
        if (cron!.Previous(time.GetUtcNow()) is not { } due || due < next)
        {
            return null;
        }
        var slot = new AgentScheduleSlot(id, schedule.Revision, due.ToUniversalTime()) { TimeZoneId = cron.TimeZone.Id };
        if (!options.CurrentValue.AllowHostedInference)
        {
            await schedules.RecordFailureAsync(slot, "agent_inference_disabled",
                "Paused because hosted inference is turned off for Taylor OS. Ask the operator to enable it, then enable the schedule again.", ct);
            return null;
        }
        try
        {
            var queued = await runs.QueueAsync($"agent-schedule:{id:N}:{slot.DueUtc.UtcTicks}", run.Definition,
                AgentRunTrigger.Cron, true, ct, run.Authorization, slot);
            return Guid.Parse(queued.Id);
        }
        catch (JobFailedException rejected) when (rejected.ErrorCode is AgentScheduleStore.ChangedCode or AgentScheduleStore.HandledCode)
        {
            return null;
        }
        catch (JobFailedException rejected) when (rejected.ErrorCode == AgentScheduleStore.OverlapCode)
        {
            await schedules.RecordSkippedAsync(slot, $"Skipped {CronSchedule.Format(cron.ToLocal(due))} because the previous scheduled run was still active.", ct);
            return null;
        }
        catch (JobFailedException rejected)
        {
            await schedules.RecordFailureAsync(slot, rejected.ErrorCode, Message(rejected), ct);
            return null;
        }
    }

    private static string Message(JobFailedException error) => error.ErrorCode switch
    {
        "agent_run_not_authorized" =>
            "Paused because the saved source approval doesn't match this schedule. Enable the schedule again to approve it.",
        "agent_target_access" =>
            "Paused because the agent no longer has access to a selected source. Check the source and its permissions, then enable the schedule again.",
        "agent_definition_stale" => "Paused because the agent changed. Review its current revision, then enable the schedule again.",
        "agent_definition_unavailable" => "Paused because the agent is archived or no longer available.",
        _ => Paused(error.UserMessage ?? "the scheduled run couldn't be queued.")
    };

    private static string Paused(string reason) => $"Paused: {reason}";
}

/// <summary>
/// Finds enabled schedules with a due tick across owners and dispatches each in its owner's scope. Only schedule
/// identifiers cross scopes; admission rechecks the schedule under the owner lock, so several schedulers are safe.
/// </summary>
internal sealed class AgentScheduleScheduler(IOwnerScopeFactory scopes, TimeProvider time, ILogger<AgentScheduleScheduler> logger,
    ITransientFailureDetector failures)
    : BackgroundService
{
    internal static readonly TimeSpan Poll = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Poll, time);
        try
        {
            do
            {
                try
                {
                    await DispatchDueAsync(stoppingToken);
                }
                catch (Exception ex) when (failures.IsTransient(ex) && !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not dispatch agent schedules; trying again later.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task<int> DispatchDueAsync(CancellationToken ct)
    {
        (Guid Owner, Guid Id)[] due;
        await using (var system = await scopes.CreateSystemScopeAsync())
        await using (var db = await system.ServiceProvider.GetRequiredService<ISystemDbContextFactory>()
            .CreateDbContextAsync(ct))
        {
            var now = time.GetUtcNow();
            due = [.. (await db.AgentSchedules.IgnoreQueryFilters().AsNoTracking()
                .Where(schedule => schedule.Enabled && schedule.NextDueUtc <= now)
                .OrderBy(schedule => schedule.NextDueUtc).Select(schedule => new { schedule.OwnerId, schedule.Id })
                .Take(500).ToArrayAsync(ct)).Select(schedule => (schedule.OwnerId, schedule.Id))];
        }

        var queued = 0;
        foreach (var (owner, id) in due)
        {
            try
            {
                await using var user = await scopes.OpenUserAsync(owner, ct);
                if (await UserAgents.Of(user).Dispatcher.DispatchAsync(id, ct) is not null)
                {
                    queued++;
                }
            }
            catch (OwnerMissingException)
            {
                logger.LogDebug("An owner was removed before its agent schedule could be dispatched.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // One schedule's failure must not stop the others; a transient one is retried on the next pass.
                logger.LogWarning("Could not dispatch agent schedule {ScheduleId} ({ExceptionType}); trying again later.",
                    id, ex.GetType().Name);
            }
        }
        return queued;
    }
}

internal static class AgentScheduleRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddAgentSchedules()
        {
            var services = builder.Builder.Services;
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AgentScheduleScheduler>());
            return builder;
        }
    }
}
