using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Weather;

public static class WeatherModule
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds saved places and weather preferences in the <c>weather</c> schema. Each opened user gets them as
        /// <c>user.SavedWeatherPlaces</c>, and its saved places as <c>user.WeatherPlaces</c>. Each place is an
        /// <see cref="IWeatherPlace"/> host whose forecast, radar and alert features come from provider links, such as
        /// <c>AddOpenMeteo()</c> and <c>AddNoaa()</c>. The user also gets Core's <c>user.DailyWeather</c>, the default
        /// place's daily forecast, which Weather contributes to the Today Paper masthead.
        /// </summary>
        public ITayOsBuilder AddWeather()
        {
            builder.Builder.Services.TryAddSingleton(new WeatherOptions
            {
                Enabled = (builder.Builder.Configuration["Weather:AllowNonCommercialOpenMeteo"] is { } configured
                    && bool.Parse(configured)) || builder.Builder.Environment.IsDevelopment()
            });
            return builder.AddWeatherModel().AddWeatherReadings().AddWeatherAgentTools()
                .AddTodaySourceRequirement<WeatherTodaySource>()
                .AddTodayPaperMastheadContributor<WeatherPaperMasthead>()
                .AddFeatureProvider<IUserFeatureContext, WeatherPlaceUserLink>();
        }
    }
}

public sealed class WeatherOptions
{
    public bool Enabled { get; init; }
}
