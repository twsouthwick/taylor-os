using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using TayOs.Models;

namespace TayOs.Jobs;

internal sealed class ProtectedJobData(IDataProtectionProvider protection, TimeProvider? time = null) : IDisposable
{
    private readonly MemoryCache _progress = new(new MemoryCacheOptions
    {
        SizeLimit = 16 * 1024 * 1024,
        Clock = new CacheClock(time ?? TimeProvider.System)
    });

    public bool TryGetProgress(JobSnapshot job, [NotNullWhen(true)] out WorkItemProgress? progress)
    {
        // Reconnecting an account can change a job's status and message without advancing UpdatedAt.
        if (_progress.TryGetValue((job.OwnerId, job.Id), out ProgressEntry? entry)
            && entry is not null && entry.ExecutionId == job.ExecutionId && entry.UpdatedAt == job.UpdatedAt
            && entry.Status == job.Status)
        {
            progress = entry.Progress;
            return true;
        }
        progress = null;
        return false;
    }

    public void CacheProgress(JobSnapshot job, WorkItemProgress progress)
    {
        // Charge by stored text length plus a minimum entry size, but retain only the dashboard projection.
        var size = Math.Max(16 * 1024, sizeof(char) * (job.Payload.Length + (job.Result?.Length ?? 0L)
            + job.Message.Length + (job.ConnectionAlias?.Length ?? 0)));
        _progress.Set((job.OwnerId, job.Id), new ProgressEntry(job.ExecutionId, job.UpdatedAt, job.Status, progress),
            new MemoryCacheEntryOptions { Size = size, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) });
    }

    public string SealResult(Guid ownerId, Guid executionId, string json) =>
        JsonSerializer.Serialize(ForExecution(ownerId, executionId).Protect(json));

    public JobResult? ReadResult(JobSnapshot job)
    {
        if (job.Result is null)
        {
            return null;
        }

        var ciphertext = JsonSerializer.Deserialize<string>(job.Result) ?? throw new JsonException("Missing protected job result.");
        return JsonSerializer.Deserialize<JobResult>(ForExecution(job.OwnerId, job.ExecutionId).Unprotect(ciphertext))
            ?? throw new JsonException("Missing job result payload.");
    }

    public bool TryReadResult(JobSnapshot job, out JobResult? result)
    {
        try
        {
            result = ReadResult(job);
            return true;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            result = null;
            return false;
        }
    }

    public bool TryReadInput(JobState job, out string? input)
    {
        try
        {
            input = job.ProtectedInput is { } protectedInput
                ? ForInput(job.OwnerId, job.ExecutionId).Unprotect(protectedInput)
                : null;
            return input is not null;
        }
        catch (CryptographicException)
        {
            input = null;
            return false;
        }
    }

    public IDataProtector ForInput(Guid ownerId, Guid executionId) =>
        protection.CreateProtector("TaylorOS.JobInput.v1", ownerId.ToString("N"), executionId.ToString("N"));

    private IDataProtector ForExecution(Guid ownerId, Guid executionId) =>
        protection.CreateProtector("TaylorOS.JobResult.v1", ownerId.ToString("N"), executionId.ToString("N"));

    public void Dispose() => _progress.Dispose();

    private sealed record ProgressEntry(Guid ExecutionId, DateTimeOffset UpdatedAt, WorkItemStatus Status, WorkItemProgress Progress);

    private sealed class CacheClock(TimeProvider time) : ISystemClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
}
