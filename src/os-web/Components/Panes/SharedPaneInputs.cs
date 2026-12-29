using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Components.Panes;

internal static class SharedPaneInputs
{
    internal static IServiceCollection AddSharedPaneInputs(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IPaneFailures, PaneFailures>();
        services.TryAddScoped<ConnectionGroups>();
        // Calendar and the Today Paper read missing calendar access through this host-owned contract.
        return services.AddConnectedAccountAccessGaps();
    }

    private sealed class PaneFailures(ITransientFailureDetector transientFailures) : IPaneFailures
    {
        public bool IsTransient(Exception exception) => transientFailures.IsTransient(exception);
        public bool IsSavedDataUnavailable(Exception exception) => exception is PersistenceAccessException
            || PersistenceAccessException.IsDatabaseAccessFailure(exception);
    }
}
