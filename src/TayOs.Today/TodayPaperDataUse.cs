using TayOs.Accounts;

namespace TayOs.Today;

/// <summary>
/// Applies each story's source account data-use policy to what curation sends to the model and what a saved edition
/// keeps. A story whose account no longer resolves is treated as display-only.
/// </summary>
internal sealed class TodayPaperDataUse
{
    private readonly Dictionary<string, AccountDataUse?> _accounts;

    private TodayPaperDataUse(Dictionary<string, AccountDataUse?> accounts) => _accounts = accounts;

    internal static async Task<TodayPaperDataUse> ReadAsync(ITayOsUser user, IEnumerable<PaperStory> stories, CancellationToken ct)
    {
        var accounts = new Dictionary<string, AccountDataUse?>(StringComparer.Ordinal);
        foreach (var alias in stories.Select(story => story.SourceAccount).OfType<string>().Distinct(StringComparer.Ordinal))
            accounts[alias] = (await user.ReadAccountAsync(alias, ct))?.DataUse;
        return new(accounts);
    }

    /// <summary>Whether curation may send the story to the model. Today has no per-run source selection.</summary>
    internal bool CanSend(PaperStory story) => !story.Sensitive && Policy(story)?.AllowsAutomaticUse == true;

    /// <summary>Whether a saved edition may keep the story. Display-only and unresolved sources aren't saved.</summary>
    internal bool CanSave(PaperStory story) => !story.Sensitive && Policy(story)?.AllowsSelectedUse == true;

    /// <summary>The saved copy of a story, expiring after its source account's maximum cache age.</summary>
    internal PaperStory Saved(PaperStory story, DateTimeOffset preparedAt) =>
        Policy(story)?.MaxCacheAge is { } age ? story with { ExpiresAt = preparedAt + age } : story;

    // Stories without a source account aren't restricted; any other alias must have been read.
    private AccountDataUse? Policy(PaperStory story) => story.SourceAccount is not { } alias
        ? AccountDataUse.Unrestricted
        : _accounts.GetValueOrDefault(alias);

    /// <summary>The snapshot without stories it may not keep, with each kept story's expiry and the lead's new position.</summary>
    internal TodayPaperSnapshot Seal(TodayPaperSnapshot draft) =>
        draft.Keep(story => CanSave(story) ? Saved(story, draft.PreparedAt) : null);
}

internal static class TodayPaperSnapshotEdits
{
    /// <summary>
    /// The snapshot with each story replaced by <paramref name="keep"/>'s result, or removed when it returns null. The lead
    /// moves with its story and is cleared when that story is removed.
    /// </summary>
    internal static TodayPaperSnapshot Keep(this TodayPaperSnapshot snapshot, Func<PaperStory, PaperStory?> keep)
    {
        PaperStoryRef? lead = null;
        var sections = snapshot.Sections.Select(section =>
        {
            var kept = new List<PaperStory>();
            for (var i = 0; i < section.Content.Items.Count; i++)
            {
                if (keep(section.Content.Items[i]) is not { } story)
                    continue;
                if (snapshot.Lead is { } reference && reference.SectionId == section.Descriptor.Id && reference.Index == i)
                    lead = new(section.Descriptor.Id, kept.Count);
                kept.Add(story);
            }
            return section with { Content = section.Content with { Items = kept } };
        }).ToArray();
        return snapshot with { Sections = sections, Lead = lead };
    }
}

internal static class TodayPaperExpiry
{
    /// <summary>
    /// The edition without saved stories past their expiry. An expired lead leaves the edition without one, and an expired
    /// curation leaves it uncurated.
    /// </summary>
    internal static TodayPaperEdition WithoutExpired(this TodayPaperEdition edition, DateTimeOffset now)
    {
        static bool Current(PaperStory story, DateTimeOffset now) => story.ExpiresAt is not { } expires || expires > now;
        var sections = edition.Sections.Select(section => section with
        {
            Content = section.Content with { Items = [.. section.Content.Items.Where(story => Current(story, now))] }
        }).ToArray();
        return edition with
        {
            Sections = sections,
            Lead = edition.Lead is { } lead && Current(lead, now) ? lead : null,
            Curation = edition.Curation is { ExpiresAt: { } curationExpires } && curationExpires <= now ? null : edition.Curation
        };
    }
}
