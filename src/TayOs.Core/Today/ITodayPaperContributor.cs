using System.Text.Json;
using TayOs.Services;
using TayOs.Today;

namespace TayOs.Papers;

/// <summary>Supplies display-only content that is never a story or a curation candidate.</summary>
public interface ITodayPaperMastheadContributor
{
    Task<PaperMastheadContent?> ReadAsync(PaperReadContext context, CancellationToken ct);
}

/// <summary>A scoped source for the current owner's saved Paper content.</summary>
public interface ITodayPaperContributor
{
    PaperSectionDescriptor Section { get; }

    Task<PaperSection<PaperStory>> ReadAsync(PaperReadContext context, CancellationToken ct);

    IEnumerable<PaperCandidate> Candidates(PaperSection<PaperStory> section, PaperReadContext context);

    /// <summary>Lower ranks win. Ties use section and story order; null opts out of the uncurated lead.</summary>
    int? LeadRank(PaperStory story, PaperReadContext context) => null;

    string? EditorialInstructions => null;

    /// <summary>Rechecks any current source grants needed to use the saved stories.</summary>
    Task<bool> HasAccessAsync(IReadOnlyList<PaperStory> stories, CancellationToken ct) => Task.FromResult(true);

    Task<PaperStory> EnrichAsync(ITayOsUser user, PaperStory story, CancellationToken ct) =>
        throw new InvalidOperationException("This source does not support story enrichment.");
}

public sealed record PaperReadContext(DateTimeOffset Now, TimeZoneInfo Zone)
{
    /// <summary>The user the edition is read for. Contributors read their per-user stores from it.</summary>
    public ITayOsUser? User { get; init; }

    public DateOnly Date => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Now, Zone).DateTime);
}

/// <summary>A globally unique candidate ID, its display story, and a separate, bounded model-facing projection.</summary>
public sealed record PaperCandidate(string Id, PaperStory Story, JsonElement Prompt, bool CanEnrich = false);
