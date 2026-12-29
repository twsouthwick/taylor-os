using System.Globalization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Ai;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Weather;

namespace TayOs.Weather;

/// <summary>A saved place selected for the forecast tool. The ID is the saved place's ID, never a model argument.</summary>
internal sealed record WeatherForecastSource(long PlaceId) : AgentToolResource;

/// <summary>A saved place selected for the official alerts tool.</summary>
internal sealed record WeatherAlertSource(long PlaceId) : AgentToolResource;

/// <summary>
/// Lists the owner's saved places for one weather capability and resolves only the selected place for the user this scope was
/// bound to. A place is selectable only while it is saved, its host has the capability and a provider supplying the
/// capability is set up. The grant revision is the saved place's revision, which changes when the place is saved again or
/// resumed. Turning a provider off fails resolution closed; turning it back on doesn't change the revision.
/// </summary>
internal abstract class WeatherPlaceScope<TResource>(ITayOsUser user) : AgentToolScopeProvider<TResource>
    where TResource : AgentToolResource
{
    protected abstract Type Capability { get; }
    protected abstract bool RequiresForecast { get; }
    protected abstract TResource Create(long placeId);

    public override async Task<IReadOnlyList<AgentToolScopeOption>> ListAsync(CancellationToken ct)
    {
        var saved = await user.SavedWeatherPlaces.ListAsync(ct);
        var enabled = await CapabilityEnabledAsync(ct);
        var options = new List<AgentToolScopeOption>(saved.Count);
        foreach (var place in saved)
        {
            var host = await user.WeatherPlaces.GetAsync(place.Location.Id, ct);
            options.Add(new(Value(place.Location.Id), host?.Name ?? place.Label ?? place.Location.City,
                !enabled || !Available(place, host)));
        }
        return options;
    }

    public override async Task<AgentToolResourceGrant<TResource>?> ResolveAsync(Guid ownerId, string value, CancellationToken ct)
    {
        if (ownerId != user.Id || ownerId == Guid.Empty || !TryParse(value, out var id))
            return null;
        var saved = (await user.SavedWeatherPlaces.ListAsync(ct)).SingleOrDefault(place => place.Location.Id == id);
        if (saved is null || saved.Revision == Guid.Empty || !Available(saved, await user.WeatherPlaces.GetAsync(id, ct))
            || !await CapabilityEnabledAsync(ct))
            return null;
        return new(Create(id), saved.Revision);
    }

    private bool Available(SavedWeatherPlace saved, IWeatherPlace? host) =>
        host is not null && host.Id == saved.Location.Id && host.Features[Capability] is not null
        && (!RequiresForecast || !saved.ResumeRequired);

    private async Task<bool> CapabilityEnabledAsync(CancellationToken ct) =>
        (await user.Providers.ListAsync(ct)).Any(choice => choice.Enabled && choice.Provider.Capabilities.Contains(Capability));

    private static string Value(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static bool TryParse(string value, out long id) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0 && Value(id) == value;
}

internal sealed class WeatherForecastScope(ITayOsUser user) : WeatherPlaceScope<WeatherForecastSource>(user)
{
    public override string ToolLabel => "Weather forecast";
    public override string ScopeLabel => "Saved weather place";
    public override string Missing => "Save a place in Weather, or resume it, then choose it here.";
    protected override Type Capability => typeof(IForecastFeature);
    protected override bool RequiresForecast => true;
    protected override WeatherForecastSource Create(long placeId) => new(placeId);
    public override string Describe(WeatherForecastSource resource) => $"Weather place: {resource.PlaceId}";
}

internal sealed class WeatherAlertScope(ITayOsUser user) : WeatherPlaceScope<WeatherAlertSource>(user)
{
    public override string ToolLabel => "Weather alerts";
    public override string ScopeLabel => "Saved weather place with official alerts";
    public override string Missing => "Save a place that an alert provider covers, and set that provider up in Settings.";
    protected override Type Capability => typeof(IAlertFeature);
    protected override bool RequiresForecast => false;
    protected override WeatherAlertSource Create(long placeId) => new(placeId);
    public override string Describe(WeatherAlertSource resource) => $"Weather place: {resource.PlaceId}";
}

internal sealed record WeatherForecastArguments(int? Days = null)
{
    internal const int MaxDays = 7;

    public int GetDays() => Days ?? 3;
    public static bool Valid(WeatherForecastArguments args) => args.GetDays() is >= 1 and <= MaxDays;
}

internal sealed record WeatherAlertArguments(int? Limit = null)
{
    internal const int MaxAlerts = 10;

    public int GetCount() => Limit ?? 5;
    public static bool Valid(WeatherAlertArguments args) => args.GetCount() is >= 1 and <= MaxAlerts;
}

/// <summary>Credit text and a public link to show with the source's data, and the licence the provider requires, if any.</summary>
internal sealed record WeatherAttribution(string Text, string? Link, string? Licence = null, string? LicenceLink = null);

/// <summary>The units every reading in a result uses, following the owner's Weather setting.</summary>
internal sealed record WeatherUnits(string Temperature, string Wind, string Precipitation);

internal sealed record WeatherNow(DateTimeOffset ModelTime, string? Condition, double? Temperature, double? FeelsLike,
    double? WindSpeed, double? Humidity, double? Precipitation);

internal sealed record WeatherDay(DateOnly Date, string? Condition, double? High, double? Low, double? PrecipitationChance,
    double? WindSpeed, double? WindGusts);

/// <summary>
/// Status is <c>available</c> with the readings, or <c>unavailable</c> when the provider couldn't be read right now.
/// </summary>
internal sealed record WeatherForecastResult(string Place, string Status, DateTimeOffset? RetrievedAt, WeatherUnits Units,
    WeatherNow? Current, WeatherDay[] Days, WeatherAttribution? Attribution)
{
    public static bool Valid(WeatherForecastResult result) => result.Place.Length is > 0 and <= WeatherAgentText.MaxName
        && result.Status is WeatherAgentText.Available or WeatherAgentText.Unavailable
        && result.Days is { Length: <= WeatherForecastArguments.MaxDays }
        && (result.Status == WeatherAgentText.Available) == (result.RetrievedAt is not null)
        && WeatherAgentText.Valid(result.Attribution);
}

internal sealed record WeatherAlertSummary(string Event, string Severity, string? Headline, string? Area,
    DateTimeOffset? Effective, DateTimeOffset? Expires, DateTimeOffset? Ends, WeatherAttribution Issuer);

/// <summary>
/// Status is <c>active</c> with the active alerts, <c>none-active</c> when the place is covered but has none,
/// <c>not-covered</c> when the provider doesn't issue alerts there, or <c>unavailable</c> when it couldn't be read now.
/// </summary>
internal sealed record WeatherAlertsResult(string Place, string Status, DateTimeOffset? RetrievedAt, WeatherAlertSummary[] Alerts)
{
    internal const string Active = "active";
    internal const string NoneActive = "none-active";
    internal const string NotCovered = "not-covered";

    public static bool Valid(WeatherAlertsResult result) => result.Place.Length is > 0 and <= WeatherAgentText.MaxName
        && result.Status is Active or NoneActive or NotCovered or WeatherAgentText.Unavailable
        && result.Alerts is { Length: <= WeatherAlertArguments.MaxAlerts }
        && (result.Status == Active) == (result.Alerts.Length > 0)
        && (result.Status == WeatherAgentText.Unavailable) == (result.RetrievedAt is null)
        && result.Alerts.All(alert => alert.Event.Length <= WeatherAgentText.MaxName && alert.Severity.Length > 0
            && alert.Headline?.Length is not > WeatherAgentText.MaxText && alert.Area?.Length is not > WeatherAgentText.MaxText
            && WeatherAgentText.Valid(alert.Issuer));
}

internal static class WeatherAgentText
{
    internal const string Available = "available";
    internal const string Unavailable = "unavailable";
    internal const int MaxName = 160;
    internal const int MaxText = 400;
    private const int MaxLink = 1024;

    public static string Clean(string value, int max = MaxName) => AiJobReplies.Clean(value, max);

    public static string? CleanOptional(string? value, int max = MaxText) =>
        string.IsNullOrWhiteSpace(value) ? null : Clean(value, max);

    /// <summary>A credential-free public HTTPS link, or null.</summary>
    public static string? Link(string? link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(uri.UserInfo) && uri.AbsoluteUri.Length <= MaxLink ? uri.AbsoluteUri : null;

    public static bool Valid(WeatherAttribution? attribution) => attribution is null
        || attribution.Text.Length is > 0 and <= MaxName && (attribution.Link is null || Link(attribution.Link) == attribution.Link)
        && attribution.Licence?.Length is not > MaxName
        && (attribution.LicenceLink is null || Link(attribution.LicenceLink) == attribution.LicenceLink);
}

/// <summary>Reads the bound place's forecast through its provider-neutral forecast feature, in the owner's units.</summary>
internal sealed class ReadWeatherForecast : IAgentToolHandler<WeatherForecastSource, WeatherForecastArguments, WeatherForecastResult>
{
    public async Task<WeatherForecastResult> ReadAsync(AgentToolContext<WeatherForecastSource> context,
        WeatherForecastArguments arguments, CancellationToken ct)
    {
        var place = await WeatherAgentPlaces.ReadAsync(context.User, context.Resource.PlaceId, ct);
        var forecast = place.Features.Get<IForecastFeature>() ?? throw new AgentToolAccessException();
        var fahrenheit = await context.User.SavedWeatherPlaces.ReadUnitAsync(ct) == TemperatureUnit.Fahrenheit;
        var name = WeatherAgentText.Clean(place.Name);
        var units = fahrenheit ? new WeatherUnits("°F", "mph", "in") : new WeatherUnits("°C", "km/h", "mm");
        WeatherReport report;
        try
        {
            report = await forecast.ReadWeatherAsync(ct);
        }
        catch (ProviderDisabledException)
        {
            throw new AgentToolAccessException();
        }
        catch (WeatherUnavailableException)
        {
            return new(name, WeatherAgentText.Unavailable, null, units, null, [], null);
        }

        var credit = forecast.Credit;
        var current = report.Current is { } now ? new WeatherNow(now.ModelTime, Condition(now.Condition),
            Temperature(now.Temperature, fahrenheit), Temperature(now.FeelsLike, fahrenheit), Wind(now.WindSpeed, fahrenheit),
            Round(now.Humidity), Precipitation(now.Precipitation, fahrenheit)) : null;
        var days = report.Forecast?.Days.Take(arguments.GetDays()).Select(day => new WeatherDay(day.Date, Condition(day.Condition),
            Temperature(day.High, fahrenheit), Temperature(day.Low, fahrenheit), Round(day.PrecipitationChance),
            Wind(day.WindSpeed, fahrenheit), Wind(day.WindGusts, fahrenheit))).ToArray() ?? [];
        return new(name, WeatherAgentText.Available, report.RetrievedAt, units, current, days,
            new(WeatherAgentText.Clean($"Weather data by {credit.Source}"), WeatherAgentText.Link(credit.SourceUrl),
                WeatherAgentText.CleanOptional(credit.Licence, WeatherAgentText.MaxName), WeatherAgentText.Link(credit.LicenceUrl)));
    }

    internal async Task<AgentReadItem[]> ReadBriefingAsync(AgentToolContext<WeatherForecastSource> context, CancellationToken ct)
    {
        var result = await ReadAsync(context, new(), ct);
        if (result.Status != WeatherAgentText.Available)
            return [new(AgentExcerpts.Item($"weather-forecast:{context.Resource.PlaceId}", $"Forecast for {result.Place}", null,
                "The forecast is temporarily unavailable."))];

        var parts = new List<string>();
        if (result.Current is { } now)
            parts.Add($"Now: {Join(now.Condition, Value(now.Temperature, result.Units.Temperature))}");
        parts.AddRange(result.Days.Select(day => $"{day.Date.ToString("ddd d MMM", CultureInfo.InvariantCulture)}: {Join(day.Condition,
            $"high {Value(day.High, result.Units.Temperature)}, low {Value(day.Low, result.Units.Temperature)}",
            day.PrecipitationChance is { } chance ? $"{chance.ToString(CultureInfo.InvariantCulture)}% precipitation" : null)}"));
        var attribution = result.Attribution!;
        parts.Add(attribution.Licence is null ? attribution.Text
            : $"{attribution.Text}, licensed under {attribution.Licence}{(attribution.LicenceLink is null ? "" : $" ({attribution.LicenceLink})")}");
        return [new(AgentExcerpts.Item($"weather-forecast:{context.Resource.PlaceId}", $"Forecast for {result.Place}",
            result.RetrievedAt, string.Join(". ", parts)), attribution.Link)];
    }

    private static string Join(params string?[] parts) => string.Join(", ", parts.Where(part => !string.IsNullOrEmpty(part)));

    private static string Value(double? value, string unit) =>
        value is { } number ? $"{number.ToString(CultureInfo.InvariantCulture)} {unit}" : "unavailable";

    private static string? Condition(WeatherCondition? condition) => condition switch
    {
        null or WeatherCondition.Unknown => null,
        { } known => known switch
        {
            WeatherCondition.MostlyClear => "mostly clear",
            WeatherCondition.PartlyCloudy => "partly cloudy",
            WeatherCondition.FreezingDrizzle => "freezing drizzle",
            WeatherCondition.FreezingRain => "freezing rain",
            _ => known.ToString().ToLowerInvariant()
        }
    };

    private static double? Round(double? value) => value is { } number ? Math.Round(number, 1) : null;
    private static double? Temperature(double? celsius, bool fahrenheit) => Round(fahrenheit ? celsius * 9 / 5 + 32 : celsius);
    private static double? Wind(double? kilometresPerHour, bool fahrenheit) => Round(fahrenheit ? kilometresPerHour / 1.609344 : kilometresPerHour);
    private static double? Precipitation(double? millimetres, bool fahrenheit) =>
        millimetres is { } value ? Math.Round(fahrenheit ? value / 25.4 : value, 2) : null;
}

/// <summary>Reads the bound place's active official alerts through its provider-neutral alert feature.</summary>
internal sealed class ReadWeatherAlerts(TimeProvider clock)
    : IAgentToolHandler<WeatherAlertSource, WeatherAlertArguments, WeatherAlertsResult>
{
    public async Task<WeatherAlertsResult> ReadAsync(AgentToolContext<WeatherAlertSource> context, WeatherAlertArguments arguments,
        CancellationToken ct)
    {
        var place = await WeatherAgentPlaces.ReadAsync(context.User, context.Resource.PlaceId, ct);
        var alerts = place.Features.Get<IAlertFeature>() ?? throw new AgentToolAccessException();
        var name = WeatherAgentText.Clean(place.Name);
        AlertReport report;
        try
        {
            report = await alerts.ReadAlertsAsync(ct);
        }
        catch (ProviderDisabledException)
        {
            throw new AgentToolAccessException();
        }
        catch (AlertsUnavailableException)
        {
            return new(name, WeatherAgentText.Unavailable, null, []);
        }

        if (report.Coverage == AlertCoverage.NotCovered)
            return new(name, WeatherAlertsResult.NotCovered, report.RetrievedAt, []);
        var now = clock.GetUtcNow();
        var active = report.Alerts.Where(alert => alert.IsActive(now)).Take(arguments.GetCount())
            .Select(alert => new WeatherAlertSummary(WeatherAgentText.Clean(alert.Event), alert.Severity.ToString().ToLowerInvariant(),
                WeatherAgentText.CleanOptional(alert.Headline), WeatherAgentText.CleanOptional(alert.Area), alert.Effective,
                alert.Expires, alert.Ends, new(WeatherAgentText.Clean(alert.Issuer), WeatherAgentText.Link(alert.IssuerLink.AbsoluteUri))))
            .ToArray();
        return new(name, active.Length > 0 ? WeatherAlertsResult.Active : WeatherAlertsResult.NoneActive, report.RetrievedAt, active);
    }

    internal async Task<AgentReadItem[]> ReadBriefingAsync(AgentToolContext<WeatherAlertSource> context, CancellationToken ct)
    {
        var result = await ReadAsync(context, new(), ct);
        var reference = $"weather-alerts:{context.Resource.PlaceId}";
        return result.Status switch
        {
            WeatherAlertsResult.Active => [.. result.Alerts.Select((alert, index) => new AgentReadItem(AgentExcerpts.Item(
                $"{reference}:{index + 1}", $"{alert.Event} for {result.Place}", alert.Effective ?? result.RetrievedAt,
                // Fixed-length details come first, so truncating a long headline or area keeps them.
                string.Join(". ", new[] { $"Severity: {alert.Severity}",
                    (alert.Ends ?? alert.Expires) is { } until
                        ? $"Until {until.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC" : null,
                    $"Issued by {alert.Issuer.Text}", alert.Headline, alert.Area is null ? null : $"Area: {alert.Area}" }
                    .Where(part => part is not null))), alert.Issuer.Link))],
            WeatherAlertsResult.NoneActive => [new(AgentExcerpts.Item(reference, $"Official alerts for {result.Place}",
                result.RetrievedAt, "No active official alerts."))],
            WeatherAlertsResult.NotCovered => [new(AgentExcerpts.Item(reference, $"Official alerts for {result.Place}",
                result.RetrievedAt, "The alert provider doesn't cover this place."))],
            _ => [new(AgentExcerpts.Item(reference, $"Official alerts for {result.Place}", null,
                "Official alerts are temporarily unavailable."))]
        };
    }
}

internal static class WeatherAgentPlaces
{
    /// <summary>The handed user's saved place with the bound ID, failing closed when it was removed.</summary>
    public static async Task<IWeatherPlace> ReadAsync(ITayOsUser user, long id, CancellationToken ct) =>
        await user.WeatherPlaces.GetAsync(id, ct) is { } place && place.Id == id ? place : throw new AgentToolAccessException();
}

internal static class WeatherAgentTools
{
    internal const string Forecast = "tayos.weather.forecast";
    internal const string Alerts = "tayos.weather.alerts";

    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddWeatherAgentTools()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(ReadWeatherForecast)))
                return builder;

            services.TryAddSingleton(TimeProvider.System);
            return builder
                .AddAgentTool<ReadWeatherForecast, WeatherForecastSource, WeatherForecastArguments, WeatherForecastResult>(Forecast,
                    "Read current conditions and the daily forecast for the selected saved weather place, in the owner's units. Days 1-7, default 3.",
                    WeatherForecastArguments.Valid, WeatherForecastResult.Valid,
                    (reader, context, ct) => reader.ReadBriefingAsync(context, ct))
                .AddAgentTool<ReadWeatherAlerts, WeatherAlertSource, WeatherAlertArguments, WeatherAlertsResult>(Alerts,
                    "Read active official weather alerts for the selected saved weather place. Status distinguishes active alerts, none active, places the provider doesn't cover and a temporarily unavailable provider. Limit 1-10, default 5.",
                    WeatherAlertArguments.Valid, WeatherAlertsResult.Valid,
                    (reader, context, ct) => reader.ReadBriefingAsync(context, ct));
        }
    }
}
