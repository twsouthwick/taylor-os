using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;

namespace TayOs.Components;

/// <summary>
/// Loads the dashboard's design style catalog from the static data file <c>wwwroot/designs.json</c>, which lists the
/// styles <c>designs.css</c> defines. The first style is the default.
/// </summary>
internal static class DesignStyles
{
    internal static DesignStyleCatalog Load()
    {
        using var stream = typeof(DesignStyles).Assembly.GetManifestResourceStream("TayOs.designs.json")
            ?? throw new InvalidOperationException("The design style catalog is missing.");
        return new(JsonSerializer.Deserialize<DesignStyle[]>(stream, JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("The design style catalog is empty."));
    }

    extension(IServiceCollection services)
    {
        /// <summary>Registers the design style catalog that the owner's saved design style is validated against.</summary>
        public IServiceCollection AddDesignStyles()
        {
            services.TryAddSingleton(_ => Load());
            return services;
        }
    }
}
