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
/// Owner-scoped cron schedule rules over <see cref="IAgentScheduleStore"/>. Every change runs under the owner lock that
/// queue admission also takes, so an edit, pause, removal or archive is ordered against a dispatch: admission rejects any
/// slot prepared for an earlier revision. New and edited schedules are paused until the owner approves and enables them.
/// </summary>
internal sealed class AgentScheduleService(ITayOsUser user, IAgentScheduleStore store, IDataProtectionProvider protection,
    IOwnerChangePublisher changes, TimeProvider time, ILogger<AgentScheduleService> logger)
{
    internal const string ChangedCode = "agent_schedule_changed";
    internal const string HandledCode = "agent_schedule_handled";
    internal const string OverlapCode = "agent_schedule_overlap";
    internal const string InvalidCode = "agent_schedule_invalid";

    public async Task<IReadOnlyList<SavedAgentSchedule>> ListAsync(CancellationToken ct) =>
        [.. (await store.ListAsync(user, ct)).Select(Read)];

    public async Task<SavedAgentSchedule?> FindAsync(Guid id, CancellationToken ct) =>
        await store.FindAsync(user, id, ct) is { } row ? Read(row) : null;

    public async Task<SavedAgentSchedule> SaveAsync(Guid? id, int? expectedRevision, string agentId, string? agentVersion,
        AgentRunToolSelection[] sources, string cronExpression, string timeZoneId, CancellationToken ct)
    {
        var expression = cronExpression.Trim();
        var zone = timeZoneId.Trim();
        if (!CronSchedule.TryParse(expression, zone, out _, out var error))
        {
            throw new JobFailedException(InvalidCode, error!);
        }
        AgentScheduleRow saved;
        if (id is { } existing)
        {
            saved = await UpdateCurrentAsync(existing, expectedRevision, schedule => Pause(schedule with
            {
                AgentId = agentId,
                AgentVersion = agentVersion,
                CronExpression = expression,
                TimeZoneId = zone
            }, sources, null, null), ct);
        }
        else
        {
            saved = Pause(new(Guid.NewGuid(), 0, agentId, agentVersion, expression, zone, false, ""), sources, null, null);
            await store.AddAsync(user, saved, ct);
        }
        Publish();
        return Read(saved);
    }

    /// <param name="requireAvailable">Checks the schedule's agent is still available, before and after enabling.</param>
    public async Task<SavedAgentSchedule> EnableAsync(Guid id, int expectedRevision, AgentScheduleRun run,
        Func<AgentDefinitionSnapshot, CancellationToken, Task> requireAvailable, CancellationToken ct)
    {
        var isPrivate = run.Definition.Id.StartsWith(SavedPrivateAgent.IdPrefix, StringComparison.Ordinal);
        if (isPrivate)
        {
            await requireAvailable(run.Definition, ct);
        }
        var saved = await UpdateCurrentAsync(id, expectedRevision, schedule =>
        {
            if (schedule.AgentId != run.Definition.Id
                || (schedule.AgentVersion is { } version && version != run.Definition.Revision))
            {
                throw AgentRunToolBindings.NotAuthorized();
            }
            var cron = Parse(schedule);
            var sources = Read(schedule).Sources;
            if (!run.Authorization.Matches(run.Definition) || run.Authorization.OwnerId != user.Id)
            {
                throw AgentRunToolBindings.NotAuthorized();
            }
            var enabled = schedule with
            {
                Enabled = true,
                NextDueUtc = cron.Next(time.GetUtcNow())?.ToUniversalTime()
                    ?? throw new JobFailedException(InvalidCode, "This schedule has no upcoming time."),
                LastErrorCode = null,
                LastError = null,
                Revision = schedule.Revision + 1
            };
            return enabled with { ProtectedConfiguration = Protect(enabled.Id, new(sources, run)) };
        }, ct);
        Publish();
        if (isPrivate)
        {
            try
            {
                // An archive that committed before the enable couldn't pause it, so check again. The enable has
                // committed, so finish the check and any pause even if the request is cancelled.
                await requireAvailable(run.Definition, CancellationToken.None);
            }
            catch (JobFailedException error)
            {
                await store.UpdateAsync(user, id, schedule => schedule.Enabled && schedule.Revision == saved.Revision
                    ? Pause(schedule, Read(schedule).Sources, error.ErrorCode, $"Paused: {error.UserMessage}") : null,
                    CancellationToken.None);
                Publish();
                throw;
            }
        }
        return Read(saved);
    }

    public async Task PauseAsync(Guid id, int expectedRevision, CancellationToken ct)
    {
        await UpdateCurrentAsync(id, expectedRevision, schedule => Pause(schedule, Read(schedule).Sources, null, null), ct);
        Publish();
    }

    public async Task DeleteAsync(Guid id, int expectedRevision, CancellationToken ct)
    {
        if (!await store.DeleteAsync(user, id, expectedRevision, ct))
        {
            throw await store.FindAsync(user, id, ct) is null ? Unavailable() : Stale();
        }
        Publish();
    }

    /// <summary>Marks a tick handled without a run, because the previous scheduled run is still active.</summary>
    public Task RecordSkippedAsync(AgentScheduleSlot slot, string message, CancellationToken ct) =>
        RecordAsync(slot, ct, schedule => schedule.NextDueUtc is { } next && next <= slot.DueUtc
            ? schedule with
            {
                NextDueUtc = Parse(schedule).Next(slot.DueUtc)?.ToUniversalTime(),
                LastDueUtc = slot.DueUtc,
                LastErrorCode = OverlapCode,
                LastError = message
            }
            : schedule);

    /// <summary>Pauses the schedule with an actionable error. The owner re-approves when enabling it again.</summary>
    public Task RecordFailureAsync(AgentScheduleSlot slot, string code, string message, CancellationToken ct) =>
        RecordAsync(slot, ct, schedule =>
            Pause(schedule with { LastDueUtc = slot.DueUtc }, TryRead(schedule)?.Sources ?? [], code, message));

    private async Task RecordAsync(AgentScheduleSlot slot, CancellationToken ct, Func<AgentScheduleRow, AgentScheduleRow> update)
    {
        if (await store.UpdateAsync(user, slot.ScheduleId, schedule =>
                schedule is not { Enabled: true } || schedule.Revision != slot.Revision ? null : update(schedule), ct) is not null)
        {
            Publish();
        }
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
        schedule.NextDueUtc = Parse(schedule.CronExpression, schedule.TimeZoneId).Next(slot.DueUtc)?.ToUniversalTime();
        schedule.LastDueUtc = schedule.LastDispatchedDueUtc = slot.DueUtc;
        // A new run is its own execution, so its job ID is also its execution ID.
        schedule.LastJobId = jobId;
        schedule.LastErrorCode = schedule.LastError = null;
    }

    /// <summary>Each schedule's revision. The archive reads them under its owner lock, which schedule changes also take.</summary>
    internal async Task<IReadOnlyDictionary<Guid, int>> ReadRevisionsAsync(CancellationToken ct) =>
        (await store.ListAsync(user, ct)).ToDictionary(schedule => schedule.Id, schedule => schedule.Revision);

    /// <summary>
    /// Pauses the enabled, unpinned schedules that run an archived private agent, directly or as a subagent. This runs
    /// after the archive commits, so <paramref name="referencingAgents"/> only pauses a schedule still at its revision in
    /// <paramref name="archivedRevisions"/>, read with it under the archive's lock. A schedule repaired and enabled again
    /// in between stays enabled unless its saved run still uses the agent.
    /// </summary>
    internal async Task PauseForArchivedAgentAsync(string agentId, IReadOnlySet<string> referencingAgents,
        IReadOnlyDictionary<Guid, int> archivedRevisions, CancellationToken ct)
    {
        var paused = false;
        foreach (var schedule in await store.ListAsync(user, ct))
        {
            if (!RunsArchivedAgent(schedule))
            {
                continue;
            }
            var updated = await store.UpdateAsync(user, schedule.Id, current =>
            {
                if (!RunsArchivedAgent(current))
                {
                    return null;
                }
                var directlyArchived = current.AgentId == agentId;
                return current with
                {
                    Enabled = false,
                    NextDueUtc = null,
                    Revision = current.Revision + 1,
                    LastErrorCode = directlyArchived ? "agent_definition_unavailable" : AgentSubagents.UnavailableCode,
                    LastError = directlyArchived ? "Paused because the agent was archived."
                        : "Paused because a pinned subagent was archived. Remove or replace its reference before enabling this schedule again."
                };
            }, ct);
            paused |= updated is not null;
        }
        if (paused)
        {
            Publish();
        }

        bool RunsArchivedAgent(AgentScheduleRow schedule) =>
            schedule.Enabled && schedule.AgentVersion is null
            && (schedule.AgentId == agentId
                || (archivedRevisions.TryGetValue(schedule.Id, out var revision) && revision == schedule.Revision
                    && referencingAgents.Contains(schedule.AgentId))
                || TryRead(schedule.Id, schedule.ProtectedConfiguration)?.Run?.Definition.Descendants()
                    .Any(node => node.Definition.Id == agentId) == true);
    }

    private async Task<AgentScheduleRow> UpdateCurrentAsync(Guid id, int? expectedRevision,
        Func<AgentScheduleRow, AgentScheduleRow> change, CancellationToken ct) =>
        await store.UpdateAsync(user, id, schedule => schedule.Revision == expectedRevision ? change(schedule) : throw Stale(), ct)
            ?? throw Unavailable();

    private void Publish() => changes.Publish(user.Id, ChangeTopic.AgentSchedules);

    private AgentScheduleRow Pause(AgentScheduleRow schedule, AgentRunToolSelection[] sources, string? code, string? message) =>
        schedule with
        {
            Enabled = false,
            NextDueUtc = null,
            LastErrorCode = code,
            LastError = message,
            Revision = schedule.Revision + 1,
            ProtectedConfiguration = Protect(schedule.Id, new(sources, null))
        };

    private static CronSchedule Parse(AgentScheduleRow schedule) => Parse(schedule.CronExpression, schedule.TimeZoneId);

    private static CronSchedule Parse(string expression, string timeZoneId) =>
        CronSchedule.TryParse(expression, timeZoneId, out var cron, out var error)
            ? cron! : throw new JobFailedException(InvalidCode, error!);

    private SavedAgentSchedule Read(AgentScheduleRow schedule)
    {
        // An unreadable row never dispatches; the owner can still see and remove it.
        var secrets = TryRead(schedule);
        return new(schedule.Id, schedule.Revision, schedule.AgentId, schedule.AgentVersion, schedule.CronExpression,
            schedule.TimeZoneId, schedule.Enabled, secrets?.Sources ?? [], schedule.Enabled ? secrets?.Run : null, schedule.NextDueUtc,
            schedule.LastDispatchedDueUtc, schedule.LastJobId, secrets is null ? "agent_schedule_unreadable" : schedule.LastErrorCode,
            secrets is null ? "This schedule's saved settings couldn't be read. Remove it and create it again." : schedule.LastError);
    }

    private AgentScheduleSecrets? TryRead(AgentScheduleRow schedule) => TryRead(schedule.Id, schedule.ProtectedConfiguration);

    private AgentScheduleSecrets? TryRead(Guid id, string protectedConfiguration)
    {
        try
        {
            return JsonSerializer.Deserialize<AgentScheduleSecrets>(Protector(id).Unprotect(protectedConfiguration));
        }
        catch (Exception error) when (error is JsonException or CryptographicException)
        {
            logger.LogWarning("Could not read agent schedule {ScheduleId} ({ExceptionType}).", id, error.GetType().Name);
            return null;
        }
    }

    private string Protect(Guid id, AgentScheduleSecrets secrets) => Protector(id).Protect(JsonSerializer.Serialize(secrets));

    private IDataProtector Protector(Guid id) => protection.CreateProtector(
        "TaylorOS.AgentSchedule.v1", user.Id.ToString("N"), id.ToString("N"));

    private static JobFailedException Unavailable() => new("agent_schedule_unavailable", "This schedule was removed.");

    internal static JobFailedException Stale() => new("agent_schedule_stale",
        "This schedule changed since you opened it. Refresh and review it before trying again.");
}

/// <summary>Saves an owner's schedules in the <c>agents</c> schema, under the owner lock.</summary>
internal sealed class AgentScheduleDbStore : IAgentScheduleStore
{
    public async Task<IReadOnlyList<AgentScheduleRow>> ListAsync(ITayOsUser user, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var rows = await db.AgentSchedules.AsNoTracking().OrderBy(schedule => schedule.AgentId).ThenBy(schedule => schedule.Id)
            .ToListAsync(ct);
        return [.. rows.Select(ToRow)];
    }

    public async Task<AgentScheduleRow?> FindAsync(ITayOsUser user, Guid id, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await db.AgentSchedules.AsNoTracking().SingleOrDefaultAsync(schedule => schedule.Id == id, ct) is { } row
            ? ToRow(row) : null;
    }

    public async Task AddAsync(ITayOsUser user, AgentScheduleRow row, CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var schedule = new AgentSchedule
        {
            Id = row.Id,
            OwnerId = locked.Db.RequiredOwnerId,
            AgentId = row.AgentId,
            CronExpression = row.CronExpression,
            TimeZoneId = row.TimeZoneId,
            ProtectedConfiguration = row.ProtectedConfiguration
        };
        Copy(row, schedule);
        locked.Db.AgentSchedules.Add(schedule);
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
    }

    public async Task<AgentScheduleRow?> UpdateAsync(ITayOsUser user, Guid id, Func<AgentScheduleRow, AgentScheduleRow?> change,
        CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        if (await locked.Db.AgentSchedules.SingleOrDefaultAsync(row => row.Id == id, ct) is not { } schedule
            || change(ToRow(schedule)) is not { } updated)
        {
            return null;
        }
        Copy(updated, schedule);
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        return ToRow(schedule);
    }

    public async Task<bool> DeleteAsync(ITayOsUser user, Guid id, int expectedRevision, CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        if (await locked.Db.AgentSchedules.SingleOrDefaultAsync(row => row.Id == id, ct) is not { } schedule
            || schedule.Revision != expectedRevision)
        {
            return false;
        }
        locked.Db.AgentSchedules.Remove(schedule);
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        return true;
    }

    private static void Copy(AgentScheduleRow row, AgentSchedule schedule)
    {
        schedule.Revision = row.Revision;
        schedule.AgentId = row.AgentId;
        schedule.AgentVersion = row.AgentVersion;
        schedule.CronExpression = row.CronExpression;
        schedule.TimeZoneId = row.TimeZoneId;
        schedule.Enabled = row.Enabled;
        schedule.ProtectedConfiguration = row.ProtectedConfiguration;
        schedule.NextDueUtc = row.NextDueUtc;
        schedule.LastDueUtc = row.LastDueUtc;
        schedule.LastDispatchedDueUtc = row.LastDispatchedDueUtc;
        schedule.LastJobId = row.LastJobId;
        schedule.LastErrorCode = row.LastErrorCode;
        schedule.LastError = row.LastError;
    }

    private static AgentScheduleRow ToRow(AgentSchedule schedule) => new(schedule.Id, schedule.Revision, schedule.AgentId,
        schedule.AgentVersion, schedule.CronExpression, schedule.TimeZoneId, schedule.Enabled, schedule.ProtectedConfiguration)
    {
        NextDueUtc = schedule.NextDueUtc,
        LastDueUtc = schedule.LastDueUtc,
        LastDispatchedDueUtc = schedule.LastDispatchedDueUtc,
        LastJobId = schedule.LastJobId,
        LastErrorCode = schedule.LastErrorCode,
        LastError = schedule.LastError
    };
}

/// <summary>Reads every owner's due schedules in a system scope.</summary>
internal sealed class AgentScheduleDueReader(ISystemDbContextFactory contexts) : IDueAgentSchedules
{
    public async Task<IReadOnlyList<DueAgentSchedule>> ReadDueAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.AgentSchedules.IgnoreQueryFilters().AsNoTracking()
            .Where(schedule => schedule.Enabled && schedule.NextDueUtc <= now)
            .OrderBy(schedule => schedule.NextDueUtc).Take(limit)
            .Select(schedule => new DueAgentSchedule(schedule.OwnerId, schedule.Id)).ToListAsync(ct);
    }
}

internal sealed class AgentScheduleDispatcher(AgentScheduleService schedules, AgentRunService runs,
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
            await schedules.RecordFailureAsync(new(id, schedule.Revision, next), AgentScheduleService.InvalidCode, Paused(error!), ct);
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
        catch (JobFailedException rejected) when (rejected.ErrorCode is AgentScheduleService.ChangedCode or AgentScheduleService.HandledCode)
        {
            return null;
        }
        catch (JobFailedException rejected) when (rejected.ErrorCode == AgentScheduleService.OverlapCode)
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
    : BackgroundService, IScheduledWork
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

    public Task RunOnceAsync(CancellationToken ct) => DispatchDueAsync(ct);

    internal async Task<int> DispatchDueAsync(CancellationToken ct)
    {
        IReadOnlyList<DueAgentSchedule> due;
        await using (var system = await scopes.CreateSystemScopeAsync())
        {
            due = await system.ServiceProvider.GetRequiredService<IDueAgentSchedules>().ReadDueAsync(time.GetUtcNow(), 500, ct);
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
            services.TryAddSingleton<IAgentScheduleStore, AgentScheduleDbStore>();
            services.TryAddScoped<IDueAgentSchedules, AgentScheduleDueReader>();
            services.TryAddSingleton<AgentScheduleScheduler>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AgentScheduleScheduler>(
                provider => provider.GetRequiredService<AgentScheduleScheduler>()));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IScheduledWork, AgentScheduleScheduler>(
                provider => provider.GetRequiredService<AgentScheduleScheduler>()));
            return builder;
        }
    }
}
