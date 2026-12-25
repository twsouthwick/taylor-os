using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Feeds;

namespace TayOs.Plugins;

public static class FeedSourceHelperExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Registers a scoped feed source helper for the News add-source UI. Registration order is display order; adding
        /// the same type again has no effect, and a later helper with an existing ID is ignored.
        /// </summary>
        public ITayOsBuilder AddFeedSourceHelper<THelper>()
            where THelper : class, IFeedSourceHelper
        {
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IFeedSourceHelper, THelper>());
            return builder;
        }
    }

    extension(IEnumerable<IFeedSourceHelper> helpers)
    {
        /// <summary>The helpers in registration order, keeping the first of any with the same ID and skipping blank IDs.</summary>
        public IReadOnlyList<IFeedSourceHelper> InDisplayOrder() =>
            [.. helpers.Where(helper => !string.IsNullOrWhiteSpace(helper.Id)).DistinctBy(helper => helper.Id, StringComparer.Ordinal)];
    }
}
