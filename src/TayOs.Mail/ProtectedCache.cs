using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace TayOs.Mail;

/// <summary>Protects mail text the module saves, per owner and mailbox or per owner and digest field.</summary>
internal sealed class ProtectedCache(IDataProtectionProvider protection)
{
    public IDataProtector ForMailbox(Guid ownerId, string alias, string field, string? messageId = null)
    {
        var protector = protection.CreateProtector("TaylorOS.WebCache.v1", ownerId.ToString("N"), alias, field);
        return messageId is null ? protector : protector.CreateProtector(messageId);
    }

    /// <summary>Protects generated Messages digest text for one owner, per field and, for thread text, per thread key.</summary>
    public IDataProtector ForMessageDigest(Guid ownerId, string field, string? threadKey = null)
    {
        var protector = protection.CreateProtector("TaylorOS.MessageDigest.v1", ownerId.ToString("N"), field);
        return threadKey is null ? protector : protector.CreateProtector(threadKey);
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
}

internal static class ProtectedCacheRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailProtection()
        {
            builder.Builder.Services.TryAddSingleton<ProtectedCache>();
            return builder;
        }
    }
}
