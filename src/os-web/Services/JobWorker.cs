using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class JobWorker(
    JobSignals signals,
    IServiceScopeFactory scopes,
    IEnumerable<JobHandlerRegistration> handlers,
    IOptions<JobRunnerOptions> options,
    TimeProvider time,
    ILogger<JobWorker> logger,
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
            await using var claimScope = await scopes.CreateSystemScopeAsync();
            job = await claimScope.ServiceProvider.GetRequiredService<IJobClaimStore>().ClaimAsync(stoppingToken);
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
            await using var userScope = scopes.CreateAsyncScope();
            var services = userScope.ServiceProvider;
            // Automatic triage sends full conversation text, which must not be kept in the session journal.
            using var sessions = job.Kind == JobKind.TriageInbox ? null : copilotSessions?.Begin(job);

            try
            {
                services.GetRequiredService<CurrentUserScope>().Bind(JobExecution.RequireUser(job));
                log = services.GetService<JobLogStore>()?.StartAttempt(job, stoppingToken);
                var jobExecution = new JobExecution(job, leases, log);
                jobExecution.Log.LogInformation("Started.");
                JobOutcome outcome;
                try
                {
                    outcome = await _handlers[job.Kind].RunAsync(services, job.Payload, jobExecution, execution.Token);
                }
                catch (FeatureUnavailableException exception)
                {
                    throw exception.ToJobFailure();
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
                if (job.Kind == JobKind.ApplyCalendarChanges && !execution.IsCancellationRequested
                    && await leases.IsCancellationRequestedAsync(job, ct))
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

internal static class JobWorkerExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers the PostgreSQL job queue, its options and signals, the orchestrator the dashboard uses, the job log,
        /// the worker and the sample dashboard jobs.
        /// </summary>
        public ITayOsBuilder AddJobs()
        {
            var services = tayOs.Builder.Services;
            if (services.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(JobWorker)))
            {
                return tayOs;
            }

            services.AddOptions<JobRunnerOptions>()
                .BindConfiguration("JobRunner")
                .Validate(options => options.MaxConcurrency > 0 && options.MaxAttempts > 0
                    && options.PollInterval >= TimeSpan.FromMilliseconds(10)
                    && options.LeaseDuration >= options.PollInterval * 3 && options.RetryDelay > TimeSpan.Zero,
                    "Jobs require positive concurrency, attempts and retry delay, a poll interval of at least 10 ms and a lease at least three times that interval.")
                .ValidateOnStart();
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<JobSignals>();
            services.AddOwnerChanges();
            services.TryAddScoped<PostgresJobQueue>();
            services.TryAddScoped<IJobQueue>(provider => provider.GetRequiredService<PostgresJobQueue>());
            services.TryAddScoped<IAgentOrchestratorService, PostgresAgentOrchestrator>();
            services.TryAddScoped<IJobHandler<DashboardJobPayload>, SyntheticDashboardJobHandler>();
            // AnalyzeDashboard uses only samples.
            services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload>(JobKind.AnalyzeDashboard, replaySafe: true));
            services.TryAddScoped<JobLogStore>();
            services.AddHostedService<JobWorker>();
            return tayOs;
        }
    }
}
