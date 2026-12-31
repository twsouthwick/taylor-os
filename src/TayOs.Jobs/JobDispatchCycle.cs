using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Jobs;

/// <summary>
/// One dispatch: claims the next job in a system scope, runs its handler as the job's opened owner while renewing the
/// lease, then finishes the job or queues its retry. The hosted <see cref="JobWorker"/> loop owns waiting, concurrency
/// and claim backoff.
/// </summary>
internal sealed class JobDispatchCycle(
    JobSignals signals,
    IOwnerScopeFactory scopes,
    IEnumerable<JobRegistration> handlers,
    IOptions<JobRunnerOptions> options,
    ILogger<JobDispatchCycle> logger,
    TimeProvider time,
    IJobExecutionJournal? copilotSessions = null,
    IEnumerable<AccountSyncSchedule>? accountSyncs = null)
{
    private readonly JobRunnerOptions _options = options.Value;
    private readonly IReadOnlyDictionary<JobKind, JobRegistration> _handlers = handlers.ToDictionary(handler => handler.Kind);
    private readonly HashSet<JobKind> _accountSyncKinds = (accountSyncs ?? []).Select(schedule => schedule.Kind).ToHashSet();

    /// <summary>
    /// Claims and runs one job. <paramref name="trackExecution"/> receives the running job instead of awaiting it.
    /// Returns false when there was no job to claim. A failed claim throws; a job's own failure is recorded on the job.
    /// </summary>
    public async Task<bool> RunOnceAsync(CancellationToken stoppingToken, Action<Task>? trackExecution = null)
    {
        JobSnapshot? job;
        await using (var claimScope = await scopes.CreateSystemScopeAsync())
        {
            job = await claimScope.ServiceProvider.GetRequiredService<IJobClaimStore>().ClaimAsync(stoppingToken);
        }

        if (job?.Status == WorkItemStatus.Running)
        {
            var execution = RunJobAsync(job, stoppingToken);
            if (trackExecution is null)
            {
                await execution;
            }
            else
            {
                trackExecution(execution);
            }
        }

        return job is not null;
    }

    private static string WithPrefix(string? userMessage, string fallback, string suffix) =>
        userMessage is null ? fallback : $"{userMessage} {suffix}";

    private async Task RunJobAsync(JobSnapshot job, CancellationToken stoppingToken)
    {
        await using var systemScope = await scopes.CreateSystemScopeAsync();
        var leases = systemScope.ServiceProvider.GetRequiredService<IJobLeaseStore>();
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var monitor = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var heartbeat = MaintainLeaseAsync(leases, job, execution, monitor.Token);
        JobLogStore.AttemptLogger? log = null;
        try
        {
            var status = WorkItemStatus.Failed;
            var message = "Job failed.";
            string? error = "handler_failed";
            JobResult? result = null;
            var backoff = TimeSpan.Zero;
            var requireCancellation = false;
            var services = systemScope.ServiceProvider;
            // A kind's registration says whether its Copilot sessions are recorded.
            using var sessions = copilotSessions is null
                || (_handlers.TryGetValue(job.Kind, out var recorded) && !recorded.RecordCopilotSessions)
                ? null : copilotSessions.Begin(job.OwnerId, job.Id, job.Attempts);

            try
            {
                // The handler reads its user only from the context. Disposing the user after the handler releases its resources.
                await using var user = await scopes.OpenUserAsync(job.OwnerId, execution.Token);
                // Handlers resolve from the opened user's own scope, so the context's user is the scope's owner.
                services = (user as IServiceScope)?.ServiceProvider
                    ?? throw new InvalidOperationException("Job handlers run in their opened user's scope.");
                if (user.Id != job.OwnerId)
                    throw new UnauthorizedAccessException("A job's handler runs only as its owner.");
                log = services.GetService<JobLogStore>()?.StartAttempt(job, stoppingToken);
                var registration = _handlers[job.Kind];
                var sync = registration.Connection != JobConnection.None && job.ConnectionAlias is not null && _accountSyncKinds.Contains(job.Kind)
                    ? services.GetRequiredService<AccountSyncStore>() : null;
                var context = new WorkerJobContext(job, user, registration.Connection, leases, log, sync);
                context.Log.LogInformation("Started.");
                if (context.Connection is { } connection &&
                    (await user.ReadAccountAsync(connection.Alias, execution.Token))?.Features.Get<AccountGrantUnreadable>() is not null)
                {
                    throw new JobReconnectException("Reconnect required. Reconnect this account in Connections before retrying.");
                }
                if (sync is not null && context.Connection is { } syncConnection)
                {
                    if (registration.Lane is not null)
                        throw new InvalidOperationException("Account sync jobs must use the default connection lane.");
                    if (await sync.IsPausedAsync(user, syncConnection.Alias, execution.Token))
                        throw new JobFailedException("account_sync_paused", "The provider has paused syncs for this account.");
                }
                var outcome = await registration.RunAsync(services.GetRequiredService<IJobHandlerResolver>(),
                    job.Payload, context, execution.Token);
                result = outcome.Result;
                status = result.FailedSteps == 0 ? WorkItemStatus.Completed : WorkItemStatus.Failed;
                message = outcome.Message;
                error = result.FailedSteps == 0 ? null : "partial_failure";
                requireCancellation = execution.IsCancellationRequested;
            }
            catch (OperationCanceledException)
            {
                // A failed heartbeat also stops the handler; without a persisted cancel let lease recovery decide.
                requireCancellation = true;
            }
            catch (TransientJobException exception)
            {
                if (job.ReplaySafe && job.Attempts < _options.MaxAttempts)
                {
                    status = WorkItemStatus.Queued;
                    backoff = TimeSpan.FromSeconds(Math.Min(300, _options.RetryDelay.TotalSeconds * Math.Pow(2, job.Attempts - 1)));
                    message = WithPrefix(exception.UserMessage, "Temporary failure. Waiting to retry.", "Waiting to retry.");
                }
                else
                {
                    message = job.ReplaySafe
                        ? WithPrefix(exception.UserMessage, "Temporary failure; retry limit reached.", "Retry limit reached.")
                        : "The outcome is unknown. Reconcile it or create a new preview before trying again.";
                }

                error = exception.ErrorCode;
            }
            catch (JobReconnectException exception)
            {
                status = WorkItemStatus.Reconnect;
                message = exception.UserMessage ?? "Reconnect the account before retrying.";
                error = exception.ErrorCode;
            }
            catch (JobFailedException exception)
            {
                message = exception.UserMessage!;
                error = exception.ErrorCode;
                logger.LogWarning("Job {JobId} failed with {ErrorCode}.", job.Id, exception.ErrorCode);
            }
            catch (ProviderDisabledException exception)
            {
                message = exception.Message;
                error = "provider_disabled";
                logger.LogInformation("Job {JobId} stopped because an integration provider is disabled.", job.Id);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                log?.LogError("Unexpected failure ({ExceptionType}).", exception.GetType().Name);
                logger.LogError("Job {JobId} failed with {ExceptionType}.", job.Id, exception.GetType().Name);
            }

            stoppingToken.ThrowIfCancellationRequested();
            if (log is not null)
            {
                if (requireCancellation || execution.IsCancellationRequested)
                {
                    log.LogInformation("Execution stopped.");
                }
                else
                {
                    switch (status)
                    {
                        case WorkItemStatus.Completed:
                            log.LogInformation("Completed.");
                            break;
                        case WorkItemStatus.Queued:
                            log.LogWarning("Temporary failure. Retrying in {RetrySeconds:0} seconds.", backoff.TotalSeconds);
                            break;
                        case WorkItemStatus.Reconnect:
                            log.LogWarning("Account reconnection required.");
                            break;
                        default:
                            log.LogError("Failed. See the job outcome for details.");
                            break;
                    }
                }
                var attemptLog = log;
                log = null;
                await attemptLog.DisposeAsync();
            }
            if (!await leases.FinishAsync(job, status, message, error, result, backoff, stoppingToken,
                    requireCancellation || execution.IsCancellationRequested))
            {
                logger.LogDebug("Job {JobId} was not finalized by this lease.", job.Id);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Leave the checkpoint and lease in PostgreSQL for recovery after shutdown.
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Could not finalize job {JobId}; its lease will expire.", job.Id);
        }
        finally
        {
            await monitor.CancelAsync();
            await heartbeat;
            if (log is not null)
            {
                await log.DisposeAsync();
            }
            signals.Worker.Pulse();
        }
    }

    private async Task MaintainLeaseAsync(IJobLeaseStore leases, JobSnapshot job, CancellationTokenSource execution, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.LeaseDuration / 3 < _options.PollInterval
            ? _options.LeaseDuration / 3 : _options.PollInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!await leases.RenewAsync(job, ct))
                {
                    await execution.CancelAsync();
                    return;
                }
                if (leases.PreservesWriteReceipts(job.Kind) && !execution.IsCancellationRequested
                    && await leases.IsCancellationRequestedAsync(job, ct))
                {
                    // Keep the lease while the in-flight provider request finishes and records its receipt.
                    await execution.CancelAsync();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not maintain the lease for job {JobId}.", job.Id);
            try
            {
                await execution.CancelAsync();
            }
            catch (AggregateException cancellationError)
            {
                logger.LogError(cancellationError, "Job {JobId} cancellation callbacks failed.", job.Id);
            }
        }
    }
}
