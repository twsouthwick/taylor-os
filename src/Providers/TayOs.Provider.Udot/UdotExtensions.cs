using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TayOs.Plugins;
using TayOs.Provider.Ibi511;
using TayOs.Services;

namespace TayOs.Provider.Udot;

public static class UdotExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Adds the UDOT Traffic camera source, which stays off until the server has its API key.</summary>
        public ITayOsBuilder AddUdot() => Ibi511Registration.Add<UdotTrafficCameras>(builder, UdotTrafficCameras.Registration);
    }
}

internal sealed class UdotTrafficCameras([FromKeyedServices(UdotTrafficCameras.Id)] ProviderHostKey key, IHttpClientFactory clients,
    TimeProvider clock, ILogger<UdotTrafficCameras> logger)
    : Ibi511Source(Registration, new("https://www.udottraffic.utah.gov/"), "UDOT", key, clients, clock, logger)
{
    private const string Id = "udot-traffic";
    internal static IntegrationProvider Registration { get; } = CameraProvider(Id, "UDOT Traffic", "Utah highway camera snapshots");
}
