using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Services.Weather;

namespace TayOs.Weather;

/// <summary>Reads the default place's forecast through whichever forecast provider is added, in the owner's unit.</summary>
internal sealed class DailyWeatherReader(IWeatherPlaces places, IServiceProvider services) : IDailyWeather
{
    public async Task<DailyWeather?> ReadAsync(DateOnly date, CancellationToken ct)
    {
        var place = (await places.ListAsync(ct)).FirstOrDefault(saved => saved.IsDefault);
        if (place is null)
            return null;
        if (services.GetService<IWeatherProvider>() is not { } provider)
            throw new DailyWeatherUnavailableException();

        WeatherReport report;
        try
        {
            report = await provider.ReadWeatherAsync(place.Location.Latitude, place.Location.Longitude, ct);
        }
        catch (WeatherUnavailableException ex)
        {
            throw new DailyWeatherUnavailableException(ex);
        }

        var day = report.Forecast?.Days.FirstOrDefault(day => day.Date == date) ?? throw new DailyWeatherUnavailableException();
        var fahrenheit = await places.ReadUnitAsync(ct) == TemperatureUnit.Fahrenheit;
        return new(place.Label ?? place.Location.City, date, InUnit(day.High, fahrenheit), InUnit(day.Low, fahrenheit),
            day.PrecipitationChance, fahrenheit, report.RetrievedAt, provider.Credit);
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
