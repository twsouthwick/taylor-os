using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Pages;

namespace TayOs.Plugins;

public static class PageBlockExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Registers a scoped block that Today and Newspaper layouts can place. Adding it again has no effect.
        /// </summary>
        public ITayOsBuilder AddPageBlock<TBlock>()
            where TBlock : class, IPageBlock
        {
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IPageBlock, TBlock>());
            return builder;
        }
    }
}
