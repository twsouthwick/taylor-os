using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using TayOs.Services;

namespace TayOs.Data;

internal sealed class ProtectedCache(IDataProtectionProvider protection)
{
    public IDataProtector ForMailbox(Guid ownerId, string alias, string field, string? messageId = null)
    {
        var protector = protection.CreateProtector("TaylorOS.WebCache.v1", ownerId.ToString("N"), alias, field);
        return messageId is null ? protector : protector.CreateProtector(messageId);
    }

    public string SealJobResult(Guid ownerId, Guid executionId, string json) =>
        JsonSerializer.Serialize(ForExecution(ownerId, executionId).Protect(json));

    public JobResult? ReadJobResult(Job job)
    {
        if (job.Result is null)
        {
            return null;
        }

        var ciphertext = JsonSerializer.Deserialize<string>(job.Result) ?? throw new JsonException("Missing protected job result.");
        return JsonSerializer.Deserialize<JobResult>(ForExecution(job.OwnerId, job.ExecutionId).Unprotect(ciphertext))
            ?? throw new JsonException("Missing job result payload.");
    }

    private IDataProtector ForExecution(Guid ownerId, Guid executionId) =>
        protection.CreateProtector("TaylorOS.JobResult.v1", ownerId.ToString("N"), executionId.ToString("N"));
}
