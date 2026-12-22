using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace TayOs.Data;

internal sealed class ProtectedCache(IDataProtectionProvider protection)
{
    public IDataProtector ForMailbox(Guid ownerId, string alias, string field, string? messageId = null)
    {
        var protector = protection.CreateProtector("TaylorOS.WebCache.v1", ownerId.ToString("N"), alias, field);
        return messageId is null ? protector : protector.CreateProtector(messageId);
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
