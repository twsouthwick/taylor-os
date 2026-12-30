using Microsoft.Extensions.Options;

namespace TayOs.Jobs;

/// <summary>
/// The hosted dispatch loop: it keeps up to <see cref="JobRunnerOptions.MaxConcurrency"/> jobs running, waits for the
/// worker signal when there's no work, and backs off after transient claim failures. <see cref="JobDispatchCycle"/> claims,
/// runs and finishes each job.
/// </summary>
internal sealed class JobWorker(
    JobDispatchCycle cycle,
    JobSignals signals,
    IOptions<JobRunnerOptions> options,
    TimeProvider time,
    ILogger<JobWorker> logger,
    ITransientFailureDetector failures) : BackgroundService
{
    private readonly JobRunnerOptions _options = options.Value;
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

                // A job pulses the signal before its task completes, so at capacity wait for a slot, not the signal.
                if (running.Count >= _options.MaxConcurrency)
                {
                    await Task.WhenAny(running);
                    continue;
                }

                if (await ClaimAndRunAsync(stoppingToken, running.Add))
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
        try
        {
            var claimed = await cycle.RunOnceAsync(stoppingToken, trackExecution);
            _claimFailures = 0;
            return claimed;
        }
        // A job's own failures are recorded on the job, so only a failed claim reaches here.
        catch (Exception exception) when (failures.IsTransient(exception) && !stoppingToken.IsCancellationRequested)
        {
            var delay = ClaimBackoff(++_claimFailures);
            logger.LogWarning(exception, "Could not claim a job; retrying in {Delay}.", delay);
            // Wait out the backoff even if new work is signalled.
            await Task.Delay(delay, time, stoppingToken);
            return true;
        }
    }

    private TimeSpan ClaimBackoff(int failures) =>
        TimeSpan.FromMilliseconds(Math.Min(MaxClaimBackoff.TotalMilliseconds,
            _options.PollInterval.TotalMilliseconds * Math.Pow(2, Math.Min(failures - 1, 10))));

    private static readonly TimeSpan MaxClaimBackoff = TimeSpan.FromSeconds(30);
}
