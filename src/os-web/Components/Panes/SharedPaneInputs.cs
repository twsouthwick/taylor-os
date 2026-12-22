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
        return services;
    }

    private sealed class PaneFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => TransientDatabaseFailure.IsTransient(exception);
        public bool IsSavedDataUnavailable(Exception exception) => exception is PersistenceAccessException
            || PersistenceAccessException.IsDatabaseAccessFailure(exception);
    }
}
