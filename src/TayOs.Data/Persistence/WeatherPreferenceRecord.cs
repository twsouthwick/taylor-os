using TayOs.Models;

namespace TayOs.Data;

internal sealed class WeatherPreferenceRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public TemperatureUnit Unit { get; set; }
}
