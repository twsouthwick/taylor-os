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
/// An account is skipped while a job of the kind is queued or running on it, when one was queued within the interval, and
/// when the latest one asked the owner to reconnect, until they do. Register the kind's job with
/// <see cref="JobCoalescing.SameKindAndConnection"/>, so a manual refresh and the scheduler's are the same job.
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
