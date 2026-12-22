using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace TayOs.Jobs;

internal sealed class ProtectedJobData(IDataProtectionProvider protection)
{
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
}
