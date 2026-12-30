using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Mountains;
using TayOs.Plugins;

namespace TayOs.Provider.AvalancheCanada;

public static class AvalancheCanadaExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Adds opt-in Avalanche Canada area forecasts for saved ski resorts.</summary>
        public ITayOsBuilder AddAvalancheCanada()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(AvalancheCanadaProvider)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<AvalancheCanadaProvider>();
            services.AddHttpClient(AvalancheCanadaProvider.Registration.Id, client =>
                    client.DefaultRequestHeaders.Accept.ParseAdd("application/geo+json, application/json"))
                .ConfigurePrimaryHttpMessageHandler(AvalancheZoneTransport.CreateHandler)
                .RemoveAllLoggers();
            return builder.AddIntegrationProvider(AvalancheCanadaProvider.Registration)
                .AddFeatureProvider<ISkiResortFeatureContext, AvalancheCanadaProvider.Link>();
        }
    }
}
