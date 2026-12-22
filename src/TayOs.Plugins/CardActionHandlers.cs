using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Cards;

namespace TayOs.Plugins;

public static class CardActionHandlerExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Registers a scoped module handler for one Adaptive Card action verb.</summary>
        public ITayOsBuilder AddCardActionHandler<THandler>()
            where THandler : class, ICardActionHandler
        {
            builder.Builder.Services.TryAddEnumerable(
                ServiceDescriptor.Scoped<ICardActionHandler, THandler>());
            return builder;
        }
    }
}
