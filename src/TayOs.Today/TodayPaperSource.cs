using TayOs.Papers;
using TayOs.Services.Weather;
using static TayOs.Today.PaperSourceState;

namespace TayOs.Today;

internal sealed class TodayPaperSource(IEnumerable<ITodayPaperContributor> contributors,
    TodayPaperFailures failures, TimeProvider clock, ILogger<TodayPaperSource> logger) : ITodayPaperSource
{
    public async Task<TodayPaperEdition> ReadAsync(ITayOsUser user, TimeZoneInfo zone, string? zoneNotice, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        var context = new PaperReadContext(clock.GetUtcNow(), zone) { User = user };
        var ordered = contributors.Select(owner => (Owner: owner, Section: owner.Section))
            .OrderBy(item => item.Section.Order).ThenBy(item => item.Section.Id, StringComparer.Ordinal).ToArray();
        if (ordered.Any(item => string.IsNullOrWhiteSpace(item.Section.Id))
            || ordered.Select(item => item.Section.Id).Distinct(StringComparer.Ordinal).Count() != ordered.Length)
            throw new InvalidOperationException("Today Paper contributors need distinct, non-empty section IDs.");

        var allSections = Task.WhenAll(ordered.Select(async item => new PaperEditionSection(item.Section,
            await ReadSectionAsync(item.Section.Label, () => item.Owner.ReadAsync(context, ct)))));
        var weather = ReadWeatherAsync(user, context.Date, ct);
        await Task.WhenAll(allSections, weather);
        var sections = await allSections;
        var lead = sections.Zip(ordered)
            .SelectMany(pair => pair.First.Content.Items.Select(story => (Story: story, Rank: pair.Second.Owner.LeadRank(story, context))))
            .Where(item => item.Rank.HasValue).OrderBy(item => item.Rank).Select(item => item.Story).FirstOrDefault();
        return TodayPaperEdition.FromSections(context.Now, zone, zoneNotice, sections, lead) with { Weather = await weather };
    }

    private async Task<PaperSection<DailyWeather>> ReadWeatherAsync(ITayOsUser user, DateOnly date, CancellationToken ct)
    {
        if (user.Features.Get<IDailyWeather>() is not { } daily)
            return Section<DailyWeather>(Disabled, "Weather is disabled.");

        try
        {
            return await daily.ReadAsync(date, ct) is { } forecast
                ? new([forecast], [])
                : Section<DailyWeather>(Missing, "No default weather place is saved.");
        }
        catch (Exception ex) when (ex is DailyWeatherUnavailableException || failures.IsUnavailable(ex))
        {
            LogUnavailable("Weather", ex);
            return Section<DailyWeather>(Failed, "The weather forecast could not be loaded.");
        }
    }

    private async Task<PaperSection<T>> ReadSectionAsync<T>(string source, Func<Task<PaperSection<T>>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (failures.IsUnavailable(ex))
        {
            LogUnavailable(source, ex);
            return Section<T>(Failed, $"Saved {source} data could not be loaded.");
        }
    }

    private void LogUnavailable(string source, Exception ex) =>
        logger.LogWarning("The Today Paper could not read {Source} ({FailureType}).", source, ex.GetType().Name);

    private static PaperSection<T> Section<T>(PaperSourceState state, string text) => new([], [new(state, text)]);
}

/// <summary>Recognizes failures that leave a saved source unavailable, so the edition shows a notice instead of failing.</summary>
internal sealed class TodayPaperFailures(ITransientFailureDetector transient)
{
    public bool IsTransient(Exception ex) => transient.IsTransient(ex);

    public bool IsUnavailable(Exception ex) => PaperReadFailures.IsUnavailable(transient, ex);
}

internal static class TodayPaperSourceRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddTodayPaperSource()
        {
            builder.Builder.Services.TryAddSingleton<TodayPaperFailures>();
            builder.Builder.Services.TryAddScoped<ITodayPaperSource, TodayPaperSource>();
            return builder;
        }
    }
}
