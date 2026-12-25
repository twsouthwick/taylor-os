using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

/// <summary>
/// Caches each job attempt's application-authored logs under the job's owner. Owners read them through their own
/// <see cref="JobLogReader"/>, which only finds the owner's jobs.
/// </summary>
internal sealed class JobLogStore(ISharedCache cache, IOwnerChangePublisher changes, TimeProvider time,
    ILogger<JobLogStore> logger)
{
    private const int RetainedAttempts = 3;
    private const int EntriesPerAttempt = 40;

    /// <summary>Reads <paramref name="jobId"/>'s recent logs when <paramref name="queue"/>'s owner has that job.</summary>
    public async Task<IReadOnlyList<JobLogEntry>> ReadAsync(IJobQueue queue, string jobId, CancellationToken ct)
    {
        if (!Guid.TryParse(jobId, out var id) || await queue.GetAsync(id, ct) is not { } job)
        {
            return [];
        }

        var entries = new List<JobLogEntry>();
        for (var attempt = Math.Max(1, job.Attempts - RetainedAttempts + 1); attempt <= job.Attempts; attempt++)
        {
            var lines = await cache.TryGetAsync<JobLogEntry[]>(CacheFeature.JobLog, CacheScope.Owner(job.OwnerId),
                Key(id, attempt), ct: ct);
            if (lines is not null)
            {
                entries.AddRange(lines);
            }
        }
        return entries;
    }

    public AttemptLogger StartAttempt(JobSnapshot job, CancellationToken stoppingToken) => new(this, job, time, stoppingToken);

    private static string Key(Guid id, int attempt) => $"{id:N}:{attempt.ToString(CultureInfo.InvariantCulture)}";

    private async Task SaveAsync(JobSnapshot job, JobLogEntry[] entries, CancellationToken ct)
    {
        try
        {
            await cache.SetAsync(CacheFeature.JobLog, CacheScope.Owner(job.OwnerId), Key(job.Id, job.Attempts), entries, ct: ct);
            changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        }
        catch (Exception ex) when (ex is InvalidOperationException or CryptographicException or JsonException)
        {
            logger.LogWarning("Could not cache logs for job {JobId} ({ExceptionType}).", job.Id, ex.GetType().Name);
        }
    }

    internal sealed class AttemptLogger : ILogger, IAsyncDisposable
    {
        private readonly Channel<JobLogEntry> _pending = Channel.CreateBounded<JobLogEntry>(new BoundedChannelOptions(EntriesPerAttempt)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        private readonly TimeProvider _time;
        private readonly int _attempt;
        private readonly Task _publisher;

        public AttemptLogger(JobLogStore store, JobSnapshot job, TimeProvider time, CancellationToken stoppingToken)
        {
            _time = time;
            _attempt = job.Attempts;
            _publisher = PublishAsync(store, job, stoppingToken);
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel level) => level is >= LogLevel.Information and < LogLevel.None;

        // Only application-authored diagnostics belong here. Never copy general application logs into this sink.
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level))
            {
                var message = formatter(state, null);
                _pending.Writer.TryWrite(new(_time.GetUtcNow(), _attempt, level.ToString(),
                    message.Length <= 500 ? message : message[..500]));
            }
        }

        private async Task PublishAsync(JobLogStore store, JobSnapshot job, CancellationToken ct)
        {
            var recent = new Queue<JobLogEntry>();
            try
            {
                while (await _pending.Reader.WaitToReadAsync(ct))
                {
                    for (var i = 0; i < EntriesPerAttempt && _pending.Reader.TryRead(out var entry); i++)
                    {
                        if (recent.Count == EntriesPerAttempt)
                        {
                            recent.Dequeue();
                        }
                        recent.Enqueue(entry);
                    }
                    await store.SaveAsync(job, recent.ToArray(), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _pending.Writer.TryComplete();
            await _publisher;
        }
    }
}

/// <summary>One user's job logs, created for the user by <see cref="UserJobsLink"/>.</summary>
internal sealed class JobLogReader(IJobQueue queue, Func<JobLogStore> store) : IJobLogReader
{
    public JobLogReader(IJobQueue queue, JobLogStore store) : this(queue, () => store)
    {
    }

    // The store is resolved on first read, so hosts without the shared log cache can still open users.
    public Task<IReadOnlyList<JobLogEntry>> ReadAsync(string jobId, CancellationToken ct) => store().ReadAsync(queue, jobId, ct);
}
