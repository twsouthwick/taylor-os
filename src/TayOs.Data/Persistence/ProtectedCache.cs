using System.Security.Cryptography;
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

    public JobResult? ReadJobResult(JobSnapshot job)
    {
        if (job.Result is null)
        {
            return null;
        }

        var ciphertext = JsonSerializer.Deserialize<string>(job.Result) ?? throw new JsonException("Missing protected job result.");
        return JsonSerializer.Deserialize<JobResult>(ForExecution(job.OwnerId, job.ExecutionId).Unprotect(ciphertext))
            ?? throw new JsonException("Missing job result payload.");
    }

    /// <summary>For display only. Resumable work must use <see cref="ReadJobResult"/> so it never runs without its saved state.</summary>
    public bool TryReadJobResult(JobSnapshot job, out JobResult? result)
    {
        try
        {
            result = ReadJobResult(job);
            return true;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            result = null;
            return false;
        }
    }

    /// <summary>
    /// Returns false when a saved value can't be decrypted, for example after the key ring was replaced. Callers treat
    /// the value as missing; the next full Inbox refresh replaces it.
    /// </summary>
    public static bool TryUnprotect(IDataProtector protector, string protectedValue, out string? value)
    {
        try
        {
            value = protector.Unprotect(protectedValue);
            return true;
        }
        catch (CryptographicException)
        {
            value = null;
            return false;
        }
    }

    private IDataProtector ForExecution(Guid ownerId, Guid executionId) =>
        protection.CreateProtector("TaylorOS.JobResult.v1", ownerId.ToString("N"), executionId.ToString("N"));

    internal IDataProtector ForJobInput(Guid ownerId, Guid executionId) =>
        protection.CreateProtector("TaylorOS.JobInput.v1", ownerId.ToString("N"), executionId.ToString("N"));

    /// <summary>Protects generated Messages digest text for one owner, per field and, for thread text, per thread key.</summary>
    public IDataProtector ForMessageDigest(Guid ownerId, string field, string? threadKey = null)
    {
        var protector = protection.CreateProtector("TaylorOS.MessageDigest.v1", ownerId.ToString("N"), field);
        return threadKey is null ? protector : protector.CreateProtector(threadKey);
    }

    /// <summary>Protects the redacted event payloads of one Copilot session for its owner.</summary>
    public IDataProtector ForCopilotSession(Guid ownerId, Guid sessionId) =>
        protection.CreateProtector("TaylorOS.CopilotSession.v1", ownerId.ToString("N"), sessionId.ToString("N"));
}
