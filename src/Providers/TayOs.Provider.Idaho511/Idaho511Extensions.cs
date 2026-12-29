using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TayOs.Plugins;
using TayOs.Provider.Ibi511;
using TayOs.Services;

namespace TayOs.Provider.Idaho511;

public static class Idaho511Extensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Adds the Idaho 511 camera source, which stays off until the server has its API key.</summary>
        public ITayOsBuilder AddIdaho511() => Ibi511Registration.Add<Idaho511Cameras>(builder, Idaho511Cameras.Registration);
    }
}

internal sealed class Idaho511Cameras([FromKeyedServices(Idaho511Cameras.Id)] ProviderHostKey key, IHttpClientFactory clients,
    TimeProvider clock, ILogger<Idaho511Cameras> logger)
    : Ibi511Source(Registration, new("https://511.idaho.gov/"), "Idaho Transportation Department", key, clients, clock, logger)
{
    private const string Id = "idaho-511";
    internal static IntegrationProvider Registration { get; } = CameraProvider(Id, "Idaho 511", "Idaho highway camera snapshots");
}
