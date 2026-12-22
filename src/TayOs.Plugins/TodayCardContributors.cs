using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Cards;

namespace TayOs.Plugins;

public static class TodayCardContributorExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Registers a scoped module card contributor for Today. Adding it again has no effect.</summary>
        public ITayOsBuilder AddTodayCardContributor<TContributor>()
            where TContributor : class, ITodayCardContributor
        {
            builder.Builder.Services.TryAddEnumerable(
                ServiceDescriptor.Scoped<ITodayCardContributor, TContributor>());
            return builder;
        }
    }
}
