using System.Text.Json;
using TayOs.Services.Weather;

namespace TayOs.Today;

internal sealed record PaperStoryRef(string SectionId, int Index);

internal sealed record TodayPaperSnapshot(DateTimeOffset PreparedAt, string ZoneId, string? ZoneNotice,
    IReadOnlyList<PaperEditionSection> Sections, PaperStoryRef? Lead, PaperCuration? Curation,
    PaperSection<DailyWeather>? Weather = null)
{
    internal const string SectionName = "todayPaper";

    internal static TodayPaperEdition? ReadEdition(JobResult? result)
    {
        if (result?.Sections?.TryGetValue(SectionName, out var snapshot) != true || snapshot.ValueKind == JsonValueKind.Null)
            return null;
        if (snapshot.ValueKind != JsonValueKind.Object)
            throw new JsonException("A Today Paper snapshot must be an object.");
        return snapshot.TryGetProperty(nameof(Sections), out var sections)
            ? snapshot.Deserialize<TodayPaperSnapshot>()?.WithStoredPaneIds(sections).ToEdition()
            : snapshot.Deserialize<LegacyTodayPaperSnapshot>()?.ToEdition();
    }

    // Editions saved before canonical pane paths stored each section's pane link as "./?pane={id}".
    private TodayPaperSnapshot WithStoredPaneIds(JsonElement stored)
    {
        if (Sections is null || stored.ValueKind != JsonValueKind.Array)
            return this;

        var raw = stored.EnumerateArray().ToArray();
        return this with
        {
            Sections = Sections.Select((section, index) =>
                section.Descriptor.Display is { PaneId: null } display && index < raw.Length && StoredPaneId(raw[index]) is { } id
                    ? section with { Descriptor = section.Descriptor with { Display = display with { PaneId = id } } }
                    : section).ToArray(),
        };
    }

    private static string? StoredPaneId(JsonElement section)
    {
        const string Query = "?pane=";
        if (section.ValueKind != JsonValueKind.Object
            || !section.TryGetProperty(nameof(PaperEditionSection.Descriptor), out var descriptor) || descriptor.ValueKind != JsonValueKind.Object
            || !descriptor.TryGetProperty(nameof(PaperSectionDescriptor.Display), out var display) || display.ValueKind != JsonValueKind.Object
            || !display.TryGetProperty("Link", out var link) || link.ValueKind != JsonValueKind.String
            || link.GetString() is not { } value || value.IndexOf(Query, StringComparison.Ordinal) is not (>= 0 and var at))
            return null;

        var id = Uri.UnescapeDataString(value[(at + Query.Length)..].Split('&', '#')[0]);
        return id.Length > 0 ? id : null;
    }

    public TodayPaperEdition ToEdition()
    {
        if (Sections is null)
            throw new JsonException("The saved Today Paper is missing its sections.");

        PaperStory? lead = null;
        if (Lead is { } reference && Sections.FirstOrDefault(section => section.Descriptor.Id == reference.SectionId) is { } section
            && reference.Index >= 0 && reference.Index < section.Content.Items.Count)
            lead = section.Content.Items[reference.Index];

        return TodayPaperEdition.FromSections(PreparedAt, TodayPaperTime.FindZone(ZoneId) ?? TimeZoneInfo.Utc,
            ZoneNotice, Sections, lead) with { Curation = Curation, Weather = Weather ?? new([], []) };
    }

    // Before contributor snapshots, this wire shape used a fixed set of properties and numeric lead sections.
    private sealed record LegacyTodayPaperSnapshot(DateTimeOffset PreparedAt, string ZoneId, string? ZoneNotice,
        PaperSection<PaperAppointment> Agenda, PaperSection<PaperCorrespondence> Mail, PaperSection<PaperReport> News,
        LegacyStoryRef? Lead, PaperCuration Curation, PaperSection<DailyWeather>? Weather = null)
    {
        public TodayPaperEdition ToEdition()
        {
            if (Agenda is null || Mail is null || News is null)
                throw new JsonException("The saved Today Paper is missing its legacy sections.");

            PaperStory? lead = Lead switch
            {
                { Section: LegacySection.Agenda, Index: var i } when i >= 0 && i < Agenda.Items.Count => Agenda.Items[i],
                { Section: LegacySection.Mail, Index: var i } when i >= 0 && i < Mail.Items.Count => Mail.Items[i],
                { Section: LegacySection.News, Index: var i } when i >= 0 && i < News.Items.Count => News.Items[i],
                _ => null,
            };
            return new(PreparedAt, TodayPaperTime.FindZone(ZoneId) ?? TimeZoneInfo.Utc, ZoneNotice, Agenda, Mail, News, lead)
            {
                Curation = Curation,
                Weather = Weather ?? new([], []),
            };
        }
    }

    private enum LegacySection { Agenda, Mail, News }

    private sealed record LegacyStoryRef(LegacySection Section, int Index);
}

internal static class TodayPaperTime
{
    internal static TimeZoneInfo? FindZone(string id) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null;
}
