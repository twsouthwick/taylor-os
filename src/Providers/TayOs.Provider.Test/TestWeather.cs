using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Weather;
using TayOs.Weather;

namespace TayOs.Provider.Test;

internal sealed class TestWeatherUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.Host.Features.Get<IUserWeatherPlaces>() is { } places)
        {
            context.Watch(IUserProviders.Changed);
            context.Watch(IIntegrationProviderFeatures.Changed);
            context.Host.Features.Set<IUserWeatherPlaces>(new TestWeatherPlaces(context.Host, context.Services, places));
        }
        return next();
    }
}

internal sealed class TestWeatherPlaces(ITayOsUser user, IServiceProvider services, IUserWeatherPlaces inner) : IUserWeatherPlaces
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<IWeatherPlace>> ListAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var saved = await inner.ListAsync(ct);
            var sample = await RefreshSampleAsync(ct);
            var real = saved.Where(place => place is not TestWeatherPlace);
            return sample is null ? [.. real] : [.. real, sample];
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IWeatherPlace?> GetAsync(long id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return id == TestWeatherPlace.PlaceId ? await RefreshSampleAsync(ct) : await inner.GetAsync(id, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Serialize with the inner reader's updates to the same keyed collection.
    private async Task<IWeatherPlace?> RefreshSampleAsync(CancellationToken ct)
    {
        var current = user.Features.GetKeyed<IWeatherPlace>(TestWeatherPlace.Key);
        var changed = new CompositeChangeToken([
            user.Changes.Watch(IUserProviders.Changed),
            user.Changes.Watch(IIntegrationProviderFeatures.Changed),
        ]);
        if (!await TestWeatherPlace.IsEnabledAsync(user, ct))
        {
            if (current is not null)
                await user.Features.RemoveKeyedAsync<IWeatherPlace>(TestWeatherPlace.Key);
            return null;
        }

        if (current is { ChangeToken.HasChanged: false })
            return current;

        var lifetime = services.GetRequiredService<FeatureHostLifetime>();
        var chain = services.GetRequiredService<IFeatureChain<IWeatherPlaceFeatureContext>>();
        var sample = new TestWeatherPlace(lifetime.CreateFeatures(), changed);
        await chain.AddFeaturesAsync(new Context(sample, services, user), ct);
        await user.Features.SetKeyedAsync<IWeatherPlace>(TestWeatherPlace.Key, sample);
        return sample;
    }

    private sealed record Context(IWeatherPlace Host, IServiceProvider Services, ITayOsUser User) : IWeatherPlaceFeatureContext;
}

internal sealed record TestWeatherPlace(IFeatureCollection Features, IChangeToken ChangeToken) : IWeatherPlace
{
    // Saved locations are strictly positive; zero is a routable ID reserved here for the synthetic host.
    internal const long PlaceId = 0;
    internal const string Key = "0";
    public long Id => PlaceId;
    public string Name => "Sample Weather Place";
    // Seattle, so the sample shows times in a real zone that isn't UTC.
    public double Latitude => 47.6062;
    public double Longitude => -122.3321;
    internal static TimeZoneInfo Zone { get; } = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    internal static async Task<bool> IsEnabledAsync(ITayOsUser user, CancellationToken ct) =>
        await user.Providers.IsEnabledAsync(TestAccounts.Kind.Id, ct) && await HasChoiceAsync(user, ct);

    internal static async Task<bool> HasChoiceAsync(ITayOsUser user, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await db.Set<TestFeatureChoice>().AnyAsync(choice =>
            choice.FeatureId == TestFeature.Weather.Id && !choice.ResumeRequired, ct);
    }
}

internal sealed class TestWeatherPlaceLink(TimeProvider clock) : IFeatureProvider<IWeatherPlaceFeatureContext>
{
    public async ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.Host is not TestWeatherPlace sample)
        {
            await next();
            return;
        }

        // Replace any bindings from ordinary provider links before Weather's readings decorator runs.
        var features = sample.Features;
        features.Set<IForecastFeature>(new Forecast(context.User, clock));
        features.Set<IRadarFeature>(null);
        features.Set<IAlertFeature>(null);
        await next();
        if (features.Get<ILatestWeatherFeature>() is { } latest)
            features.Set<ILatestWeatherFeature>(new Latest(sample.ChangeToken, latest));
    }

    private sealed class Latest(IChangeToken changed, ILatestWeatherFeature inner) : ILatestWeatherFeature
    {
        public LatestWeather Read() => changed.HasChanged ? LatestWeather.None : inner.Read();
    }

    private sealed class Forecast(ITayOsUser user, TimeProvider clock) : IForecastFeature
    {
        private const string Documentation = "https://github.com/twsouthwick/taylor-os/blob/main/DEVELOPER.md";
        public WeatherCredit Credit { get; } = new("Taylor OS Test provider", Documentation, "Synthetic fixture", Documentation);

        public async Task<WeatherReport> ReadWeatherAsync(CancellationToken ct)
        {
            await user.Providers.RequireEnabledAsync(TestAccounts.Provider, ct);
            if (!await TestWeatherPlace.HasChoiceAsync(user, ct))
                throw new WeatherUnavailableException();

            var zone = TestWeatherPlace.Zone;
            var now = clock.GetUtcNow();
            var local = TimeZoneInfo.ConvertTime(now, zone);
            var hour = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero);
            var today = DateOnly.FromDateTime(local.DateTime);
            var days = Enumerable.Range(0, 7).Select(index =>
            {
                var date = today.AddDays(index);
                return new DailyForecast(date, 19 + index % 3, 9, 20, 14, 22,
                    At(date, new(7, 50 + index), zone), At(date, new(16, 20 + index), zone)) { Condition = WeatherCondition.PartlyCloudy };
            }).ToArray();
            var hours = Enumerable.Range(0, 24).Select(index =>
            {
                var time = hour.AddHours(index);
                var day = days.First(day => day.Date == DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, zone).DateTime));
                return new HourlyForecast(time, 12 + index % 8, index < 6 ? 10 : 35, 14, 22)
                {
                    Condition = index < 6 ? WeatherCondition.PartlyCloudy : WeatherCondition.Cloudy,
                    IsDay = time >= day.Sunrise && time < day.Sunset,
                };
            }).ToArray();
            return new(now, new(hour, hours[0].Temperature, 11, 14, 62, 0)
            {
                Condition = hours[0].Condition,
                IsDay = hours[0].IsDay,
            }, new(zone, hours, days));
        }

        // Sunrise and sunset fall well clear of the zone's 2 AM clock changes.
        private static DateTimeOffset At(DateOnly date, TimeOnly time, TimeZoneInfo zone)
        {
            var local = date.ToDateTime(time);
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        }
    }
}
