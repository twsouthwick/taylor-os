namespace TayOs.Data;

internal sealed class WeatherPlaceRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public long Id { get; init; }
    public required string City { get; init; }
    public string? Region { get; init; }
    public string? Country { get; init; }
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public string? Label { get; set; }
    public bool IsDefault { get; set; }
}
