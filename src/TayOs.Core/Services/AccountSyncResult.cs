using System.Text.Json.Serialization;

namespace TayOs.Services;

/// <summary>The provider's remaining request budget, the reserve it wants to keep, and when its budget resets.</summary>
public sealed record AccountSyncBudget
{
    public AccountSyncBudget(int remaining, int reserve, DateTimeOffset resetsAtUtc)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(remaining);
        ArgumentOutOfRangeException.ThrowIfNegative(reserve);
        Remaining = remaining;
        Reserve = reserve;
        ResetsAtUtc = resetsAtUtc.ToUniversalTime();
    }

    public int Remaining { get; }
    public int Reserve { get; }
    public DateTimeOffset ResetsAtUtc { get; }
}

/// <summary>Optional timing feedback from a provider. Providers interpret their own response headers.</summary>
public sealed record AccountSyncHints(DateTimeOffset? NotBeforeUtc = null, AccountSyncBudget? Budget = null);

public enum AccountSyncStatus
{
    Updated,
    NotModified,
    Deferred
}

/// <summary>A provider feature's sync response. Apply data only for <see cref="AccountSyncStatus.Updated"/>.</summary>
public sealed class AccountSyncResult<T> where T : notnull
{
    private AccountSyncResult(AccountSyncStatus status, T? data, string? nextCursor, AccountSyncHints? hints)
    {
        Status = status;
        Data = data;
        NextCursor = nextCursor;
        Hints = hints;
    }

    public AccountSyncStatus Status { get; }
    public T? Data { get; }

    [JsonIgnore]
    public AccountSyncHints? Hints { get; }

    /// <summary>A replacement for the request cursor, when supplied. Never put it in dashboard results or logs.</summary>
    [JsonIgnore]
    public string? NextCursor { get; }

    public static AccountSyncResult<T> Updated(T data, string? nextCursor = null, AccountSyncHints? hints = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        return new(AccountSyncStatus.Updated, data, nextCursor, hints);
    }

    public static AccountSyncResult<T> NotModified(AccountSyncHints? hints = null) =>
        new(AccountSyncStatus.NotModified, default, null, hints);

    public static AccountSyncResult<T> Deferred(AccountSyncHints hints)
    {
        ArgumentNullException.ThrowIfNull(hints);
        return new(AccountSyncStatus.Deferred, default, null, hints);
    }
}
