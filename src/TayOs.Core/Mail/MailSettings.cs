namespace TayOs.Mail;

/// <summary>The current owner's per-account mail settings, kept by the mail module.</summary>
public interface IMailSettings
{
    /// <summary>The aliases of the owner's accounts with cleanup enabled.</summary>
    Task<IReadOnlySet<string>> CleanupEnabledAsync(CancellationToken ct);

    /// <summary>
    /// Turns cleanup moves on or off for one of the owner's accounts. Turn it on only after the owner granted the extra
    /// permission to move mail, passing the revision of the grant that has it. Returns false when the account isn't
    /// connected, or <paramref name="grantRevision"/> is set and the account has since been reconnected.
    /// </summary>
    Task<bool> SetCleanupEnabledAsync(string alias, bool enabled, Guid? grantRevision, CancellationToken ct);
}
