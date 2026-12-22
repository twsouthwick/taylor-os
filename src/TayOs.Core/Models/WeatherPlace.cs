namespace TayOs.Models;

public sealed record WeatherLocation(long Id, string City, string? Region, string? Country, double Latitude, double Longitude)
{
    public const int MaxNameLength = 200;

    public bool IsValid => Id > 0 && !string.IsNullOrWhiteSpace(City) && City.Length <= MaxNameLength
        && Region?.Length is not > MaxNameLength && Country?.Length is not > MaxNameLength
        && Latitude is >= -90 and <= 90 && Longitude is >= -180 and <= 180;
}

public sealed record SavedWeatherPlace(WeatherLocation Location, string? Label, bool IsDefault)
{
    public const int MaxLabelLength = 80;
}

public enum SaveWeatherPlaceResult
{
    Saved,
    AlreadySaved,
    LimitReached,
}

/// <summary>The owner's weather units. Fahrenheit also shows wind in mph and precipitation in inches.</summary>
public enum TemperatureUnit
{
    Celsius,
    Fahrenheit,
}
