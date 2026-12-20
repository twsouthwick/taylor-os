using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;

namespace TayOs.Services;

/// <summary>
/// Deletes a module's expired data. The platform's retention service runs every policy about once an hour in a system
/// scope, so a policy prunes every owner's rows at once. It must not read owner data into memory or call providers.
/// </summary>
public interface IRetentionPolicy
{
    /// <summary>Deletes what expired by <paramref name="now"/>. A transient database failure is retried on the next run.</summary>
    Task PruneAsync(DateTimeOffset now, CancellationToken ct);
}

public static class RetentionPolicyExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>Adds <typeparamref name="TPolicy"/> to the policies retention runs. Adding it again has no effect.</summary>
        public ITayOsBuilder AddRetentionPolicy<TPolicy>() where TPolicy : class, IRetentionPolicy
        {
            tayOs.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRetentionPolicy, TPolicy>());
            return tayOs;
        }
    }
}
