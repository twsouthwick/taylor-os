using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;

namespace TayOs.Provider.AvalancheOrg;

public static class AvalancheOrgExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Adds opt-in, public US avalanche danger forecasts for saved ski resorts.</summary>
        public ITayOsBuilder AddAvalancheOrg()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(AvalancheOrgProvider)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<AvalancheOrgProvider>();
            services.AddHttpClient(AvalancheOrgProvider.Registration.Id, client =>
                    client.DefaultRequestHeaders.Accept.ParseAdd("application/geo+json, application/json"))
                .ConfigurePrimaryHttpMessageHandler(AvalancheZoneTransport.CreateHandler)
                .RemoveAllLoggers();
            return builder.AddIntegrationProvider(AvalancheOrgProvider.Registration)
                .AddFeatureProvider<Mountains.ISkiResortFeatureContext, AvalancheOrgProvider.Link>();
        }
    }
}
