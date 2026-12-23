using TayOs.Plugins;

namespace TayOs.Weather;

public static class WeatherModule
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds saved places and weather preferences in the <c>weather</c> schema. Forecasts, radar and alerts come from
        /// the provider assemblies, such as <c>AddOpenMeteo()</c> and <c>AddNoaa()</c>. Also registers Core's
        /// <c>IDailyWeather</c>, the default place's daily forecast that other modules such as the Today Paper read.
        /// </summary>
        public ITayOsBuilder AddWeather() => builder
            .AddWeatherModel()
            .AddWeatherPlaces()
            .AddDailyWeather();
    }
}
