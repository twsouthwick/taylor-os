using System.Text.Json;
using System.Text.Json.Serialization;

namespace TayOs.Today;

internal sealed record PaperStoryRef(string SectionId, int Index);

internal sealed record TodayPaperSnapshot(DateTimeOffset PreparedAt, string ZoneId, string? ZoneNotice,
    IReadOnlyList<PaperEditionSection> Sections, PaperStoryRef? Lead, PaperCuration? Curation,
    [property: JsonRequired] IReadOnlyList<PaperMastheadContent> Masthead)
{
    internal const string SectionName = "todayPaper";

    internal static TodayPaperEdition? ReadEdition(JobResult? result)
    {
        if (result?.Sections?.TryGetValue(SectionName, out var snapshot) != true || snapshot.ValueKind == JsonValueKind.Null)
            return null;
        if (snapshot.ValueKind != JsonValueKind.Object)
            throw new JsonException("A Today Paper snapshot must be an object.");
        return snapshot.Deserialize<TodayPaperSnapshot>()?.ToEdition();
    }

    public TodayPaperEdition ToEdition()
    {
        if (Sections is null)
            throw new JsonException("The saved Today Paper is missing its sections.");
        if (Masthead is null)
            throw new JsonException("The saved Today Paper is missing its masthead.");

        PaperStory? lead = null;
        if (Lead is { } reference && Sections.FirstOrDefault(section => section.Descriptor.Id == reference.SectionId) is { } section
            && reference.Index >= 0 && reference.Index < section.Content.Items.Count)
            lead = section.Content.Items[reference.Index];

        return TodayPaperEdition.FromSections(PreparedAt, TodayPaperTime.FindZone(ZoneId) ?? TimeZoneInfo.Utc,
            ZoneNotice, Sections, lead) with { Curation = Curation, Masthead = Masthead };
    }
}

internal static class TodayPaperTime
{
    internal static TimeZoneInfo? FindZone(string id) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null;
}
