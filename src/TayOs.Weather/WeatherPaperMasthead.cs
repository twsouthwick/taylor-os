using System.Globalization;
using Microsoft.Extensions.Logging;
using TayOs.Papers;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Weather;
using TayOs.Today;

namespace TayOs.Weather;

internal sealed class WeatherPaperMasthead(ITransientFailureDetector transient,
    ILogger<WeatherPaperMasthead> logger) : ITodayPaperMastheadContributor
{
    public async Task<PaperMastheadContent?> ReadAsync(PaperReadContext context, CancellationToken ct)
    {
        if (context.User?.DailyWeather is not { } daily)
            return null;

        try
        {
            return await daily.ReadAsync(context.Date, ct) is { } forecast ? new(Format(forecast)) : null;
        }
        catch (Exception ex) when (ex is DailyWeatherUnavailableException || PaperReadFailures.IsUnavailable(transient, ex))
        {
            logger.LogWarning("The Today Paper could not read the weather forecast ({FailureType}).", ex.GetType().Name);
            return new(null, "The weather forecast could not be loaded.");
        }
    }

    private static string Format(DailyWeather day)
    {
        var unit = day.Fahrenheit ? "°F" : "°C";
        var parts = new List<string> { day.Place };
        if (day.High is { } high) parts.Add($"High {Whole(high)}{unit}");
        if (day.Low is { } low) parts.Add($"Low {Whole(low)}{unit}");
        if (day.PrecipitationChance is { } chance) parts.Add($"{Whole(chance)}% chance of precipitation");
        return string.Join(" · ", parts);
    }

    private static string Whole(double value) => Math.Round(value).ToString("0", CultureInfo.InvariantCulture);
}
