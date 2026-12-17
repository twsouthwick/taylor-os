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
    ILogger<JobWorker> logger) : BackgroundService
{
    private readonly JobRunnerOptions _options = options.Value;
    private readonly IReadOnlyDictionary<JobKind, JobHandlerRegistration> _handlers = handlers.ToDictionary(handler => handler.Kind);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var running = new List<Task>();
        var claimFailures = 0;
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

                if (running.Count < _options.MaxConcurrency)
                {
                    try
                    {
                        var job = await queue.ClaimAsync(stoppingToken);
                        claimFailures = 0;
                        if (job is not null)
                        {
                            if (job.Status == WorkItemStatus.Running)
                            {
                                running.Add(RunJobAsync(job, stoppingToken));
                            }

                            continue;
                        }
                    }
                    catch (Exception exception) when (TransientDatabaseFailure.IsTransient(exception) && !stoppingToken.IsCancellationRequested)
                    {
                        claimFailures++;
                        var delay = ClaimBackoff(claimFailures);
                        logger.LogWarning(exception, "Could not claim a job; retrying in {Delay}.", delay);
                        // Wait out the backoff even if new work is signalled, so an outage is not polled in a hot loop.
                        await Task.Delay(delay, stoppingToken);
                        continue;
                    }
                }

                await signals.Worker.WaitAsync(_options.PollInterval, stoppingToken);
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

            try
            {
                JobOutcome outcome;
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var handler = _handlers[job.Kind];
                    outcome = await handler.RunAsync(scope.ServiceProvider, job.Payload, new JobExecution(job, queue), execution.Token);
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
                logger.LogError("Job {JobId} failed with {ExceptionType}.", job.Id, exception.GetType().Name);
            }

            stoppingToken.ThrowIfCancellationRequested();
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

    private async Task MaintainLeaseAsync(JobSnapshot job, CancellationTokenSource execution, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.LeaseDuration / 3 < _options.PollInterval
            ? _options.LeaseDuration / 3 : _options.PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!await queue.RenewAsync(job, ct))
                {
                    await execution.CancelAsync();
                    return;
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
