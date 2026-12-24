using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Weather;

namespace TayOs.Weather;

/// <summary>Reads the default place's forecast through its <see cref="IForecastFeature"/>, in the owner's unit.</summary>
internal sealed class DailyWeatherReader(IWeatherPlaces places, ITayOsUser user) : IDailyWeather
{
    public async Task<DailyWeather?> ReadAsync(DateOnly date, CancellationToken ct)
    {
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
        catch (WeatherUnavailableException ex)
        {
            throw new DailyWeatherUnavailableException(ex);
        }

        var day = report.Forecast?.Days.FirstOrDefault(day => day.Date == date) ?? throw new DailyWeatherUnavailableException();
        var fahrenheit = await places.ReadUnitAsync(ct) == TemperatureUnit.Fahrenheit;
        return new(place.Name, date, InUnit(day.High, fahrenheit), InUnit(day.Low, fahrenheit),
            day.PrecipitationChance, fahrenheit, report.RetrievedAt, forecast.Credit);
    }

    private static double? InUnit(double? celsius, bool fahrenheit) => fahrenheit ? celsius * 9 / 5 + 32 : celsius;
}

internal static class DailyWeatherRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddDailyWeather()
        {
            builder.Builder.Services.TryAddScoped<IDailyWeather, DailyWeatherReader>();
            return builder;
        }
    }
}
