using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class JobWorker(
    IJobQueue queue,
    JobSignals signals,
    IServiceScopeFactory scopes,
    IEnumerable<JobHandlerRegistration> handlers,
    IOptions<JobRunnerOptions> options,
    TimeProvider time,
    ILogger<JobWorker> logger,
    JobLogStore? jobLogs = null,
    CopilotSessionJournal? copilotSessions = null) : BackgroundService
{
    private readonly JobRunnerOptions _options = options.Value;
    private readonly IReadOnlyDictionary<JobKind, JobHandlerRegistration> _handlers = handlers.ToDictionary(handler => handler.Kind);
    private int _claimFailures;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var running = new List<Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                for (var index = running.Count - 1; index >= 0; index--)
                {
                    if (running[index].IsCompleted)
                    {
                        await running[index];
                        running.RemoveAt(index);
                    }
                }

                if (running.Count < _options.MaxConcurrency && await ClaimAndRunAsync(stoppingToken, running.Add))
                {
                    continue;
                }

                await signals.Worker.WaitAsync(_options.PollInterval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await Task.WhenAll(running);
        }
    }

    // The dispatcher may track the job while claiming in other lanes; a direct call awaits it.
    // Returns false only when there was no work and the dispatcher should wait for a signal.
    internal async Task<bool> ClaimAndRunAsync(CancellationToken stoppingToken, Action<Task>? trackExecution = null)
    {
        JobSnapshot? job;
        try
        {
            job = await queue.ClaimAsync(stoppingToken);
            _claimFailures = 0;
        }
        catch (Exception exception) when (TransientDatabaseFailure.IsTransient(exception) && !stoppingToken.IsCancellationRequested)
        {
            var delay = ClaimBackoff(++_claimFailures);
            logger.LogWarning(exception, "Could not claim a job; retrying in {Delay}.", delay);
            // Wait out the backoff even if new work is signalled.
            await Task.Delay(delay, time, stoppingToken);
            return true;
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

    private TimeSpan ClaimBackoff(int failures) =>
        TimeSpan.FromMilliseconds(Math.Min(MaxClaimBackoff.TotalMilliseconds,
            _options.PollInterval.TotalMilliseconds * Math.Pow(2, Math.Min(failures - 1, 10))));

    private static readonly TimeSpan MaxClaimBackoff = TimeSpan.FromSeconds(30);

    private static string WithPrefix(string? userMessage, string fallback, string suffix) =>
        userMessage is null ? fallback : $"{userMessage} {suffix}";

    private async Task RunJobAsync(JobSnapshot job, CancellationToken stoppingToken)
    {
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var monitor = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var heartbeat = MaintainLeaseAsync(job, execution, monitor.Token);
        try
        {
            var status = WorkItemStatus.Failed;
            var message = "Job failed.";
            string? error = "handler_failed";
            JobResult? result = null;
            var backoff = TimeSpan.Zero;
            var requireCancellation = false;
            await using var log = jobLogs?.StartAttempt(job, stoppingToken);
            // Copilot sessions the handler runs are journaled under the job's owner, not a request identity.
            using var sessions = copilotSessions?.Begin(job);

            try
            {
                JobOutcome outcome;
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var handler = _handlers[job.Kind];
                    var jobExecution = new JobExecution(job, queue, log);
                    jobExecution.Log.LogInformation("Started.");
                    outcome = await handler.RunAsync(scope.ServiceProvider, job.Payload, jobExecution, execution.Token);
                }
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
                await log.DisposeAsync();
            }
            if (sessions is not null)
            {
                await FinishSessionsAsync(sessions, requireCancellation || execution.IsCancellationRequested
                    ? CopilotSessionStatus.Cancelled
                    : status == WorkItemStatus.Completed ? CopilotSessionStatus.Completed : CopilotSessionStatus.Failed, stoppingToken);
            }
            if (!await queue.FinishAsync(job, status, message, error, result, backoff, stoppingToken,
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
            signals.Worker.Pulse();
        }
    }

    // Sessions end before their job so a finished job never shows a running session. Retention ends any that are missed.
    private async Task FinishSessionsAsync(CopilotSessionAttempt sessions, CopilotSessionStatus status, CancellationToken stoppingToken)
    {
        try
        {
            await sessions.FinishAsync(status, stoppingToken);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("Could not end the Copilot sessions of job {JobId} ({ExceptionType}); retention will end them.",
                sessions.JobId, exception.GetType().Name);
        }
    }

    private async Task MaintainLeaseAsync(JobSnapshot job, CancellationTokenSource execution, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.LeaseDuration / 3 < _options.PollInterval
            ? _options.LeaseDuration / 3 : _options.PollInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!await queue.RenewAsync(job, ct))
                {
                    await execution.CancelAsync();
                    return;
                }
                if (job.Kind == JobKind.ApplyCalendarChanges && !execution.IsCancellationRequested
                    && await queue.GetAsync(job.OwnerId, job.Id, ct) is { CancelRequested: true })
                {
                    // Keep the lease while the in-flight Graph request finishes and its receipt is recorded.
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
