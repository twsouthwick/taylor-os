using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Services;

/// <summary>
/// Keeps one kind of account data current: every <see cref="Interval"/>, the platform scheduler queues a
/// <see cref="Kind"/> job for each account, of every owner, whose bound features include <see cref="Feature"/>. Register it
/// with <see cref="AccountSyncExtensions.AddAccountSync{TFeature}(ITayOsBuilder, JobKind, TimeSpan, string, string)"/>.
/// </summary>
/// <remarks>
/// An account is skipped while a job of the kind is queued or running on it, when one was queued within the interval,
/// during a provider-requested pause, and when the latest one asked the owner to reconnect, until they do. Keep the
/// default connection lane and register the job with <see cref="JobCoalescing.SameKindAndConnection"/>, so syncs on the
/// same account run one at a time and manual and scheduled refreshes coalesce.
/// </remarks>
public sealed record AccountSyncSchedule(JobKind Kind, Type Feature, TimeSpan Interval)
{
    /// <summary>The shortest interval a schedule can have.</summary>
    public static TimeSpan MinimumInterval { get; } = TimeSpan.FromMinutes(1);

    /// <summary>The dashboard source the queued job is shown under, such as "mail".</summary>
    public string Source { get; init; } = "accounts";

    /// <summary>The queued job's title.</summary>
    public string Title { get; init; } = "Scheduled sync";
}

public static class AccountSyncExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Queues <paramref name="kind"/> every <paramref name="interval"/> for each account whose bound features include
        /// <typeparamref name="TFeature"/>. Registering a kind again keeps the first schedule.
        /// </summary>
        public ITayOsBuilder AddAccountSync<TFeature>(JobKind kind, TimeSpan interval, string source = "accounts",
            string title = "Scheduled sync") where TFeature : class
        {
            tayOs.Builder.Services.AddAccountSync<TFeature>(kind, interval, source, title);
            return tayOs;
        }
    }

    extension(IServiceCollection services)
    {
        /// <inheritdoc cref="AddAccountSync{TFeature}(ITayOsBuilder, JobKind, TimeSpan, string, string)"/>
        public IServiceCollection AddAccountSync<TFeature>(JobKind kind, TimeSpan interval, string source = "accounts",
            string title = "Scheduled sync") where TFeature : class
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(interval, AccountSyncSchedule.MinimumInterval);
            ArgumentException.ThrowIfNullOrWhiteSpace(source);
            ArgumentException.ThrowIfNullOrWhiteSpace(title);
            if (!services.Any(service => !service.IsKeyedService && service.ImplementationInstance is AccountSyncSchedule schedule
                    && schedule.Kind == kind))
            {
                services.AddSingleton(new AccountSyncSchedule(kind, typeof(TFeature), interval) { Source = source, Title = title });
            }
            return services;
        }
    }
}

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

/// <summary>One job attempt's sync state, bound to its account, kind and grant revision.</summary>
public interface IAccountSyncRun
{
    /// <summary>The last applied cursor for this kind and grant. Do not put it in job input, output or logs.</summary>
    [JsonIgnore]
    string? Cursor { get; }

    /// <summary>Records timing feedback even if applying data later fails.</summary>
    Task ReportHintsAsync(AccountSyncHints hints, CancellationToken ct);

    /// <summary>Records a replacement cursor only after the corresponding provider data has been durably applied.</summary>
    Task AdvanceCursorAsync(string cursor, CancellationToken ct);
}
