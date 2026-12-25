using TayOs.Services;
using TayOs.Services.Weather;

namespace TayOs.Weather;

/// <summary>Reads the default place's forecast through its <see cref="IForecastFeature"/>, in the owner's unit.</summary>
internal sealed class DailyWeatherReader(ITayOsUser user) : IDailyWeather
{
    public async Task<DailyWeather?> ReadAsync(DateOnly date, CancellationToken ct)
    {
        var places = user.SavedWeatherPlaces;
        var saved = (await places.ListAsync(ct)).FirstOrDefault(saved => saved.IsDefault);
        if (saved is null)
            return null;
        var place = await user.WeatherPlaces.GetAsync(saved.Location.Id, ct);
        if (place?.Features.Get<IForecastFeature>() is not { } forecast)
            throw new DailyWeatherUnavailableException();

        WeatherReport report;
        try
        {
            report = await forecast.ReadWeatherAsync(ct);
        }
        catch (Exception ex) when (ex is WeatherUnavailableException or ProviderDisabledException)
        {
            throw new DailyWeatherUnavailableException(ex);
        }

        var day = report.Forecast?.Days.FirstOrDefault(day => day.Date == date) ?? throw new DailyWeatherUnavailableException();
        var fahrenheit = await places.ReadUnitAsync(ct) == TemperatureUnit.Fahrenheit;
        return new(place.Name, date, InUnit(day.High, fahrenheit), InUnit(day.Low, fahrenheit),
            day.PrecipitationChance, fahrenheit, report.RetrievedAt);
    }

    private static double? InUnit(double? celsius, bool fahrenheit) => fahrenheit ? celsius * 9 / 5 + 32 : celsius;
}
