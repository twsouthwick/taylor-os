using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Papers;
using TayOs.Services;

namespace TayOs.Plugins;

public static class PaperReadFailures
{
    public static bool IsUnavailable(ITransientFailureDetector transient, Exception ex) =>
        ex is InvalidOperationException or PersistenceAccessException
        || transient.IsTransient(ex) || PersistenceAccessException.IsDatabaseAccessFailure(ex);
}

public static class TodayPaperContributorExtensions
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddTodayPaperMastheadContributor<T>()
            where T : class, ITodayPaperMastheadContributor
        {
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<ITodayPaperMastheadContributor, T>());
            return builder;
        }

        public ITayOsBuilder AddTodayPaperContributor<T>()
            where T : class, ITodayPaperContributor
        {
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<ITodayPaperContributor, T>());
            return builder;
        }
    }
}
