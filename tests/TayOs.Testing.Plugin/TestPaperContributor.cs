using System.Text.Json;
using TayOs.Papers;
using TayOs.Today;

namespace TayOs.Testing.Plugin;

public sealed class TestPaperContributor : ITodayPaperContributor
{
    public PaperSectionDescriptor Section => new("test-library", "Library", 40);

    public Task<PaperSection<PaperStory>> ReadAsync(PaperReadContext context, CancellationToken ct) =>
        Task.FromResult<PaperSection<PaperStory>>(new([new PaperArticle("Library hours", "The library closes at six.")],
            [new(PaperSourceState.Stale, "Check today's hours before leaving.")]));

    public int? LeadRank(PaperStory story, PaperReadContext context) => 5;

    public IEnumerable<PaperCandidate> Candidates(PaperSection<PaperStory> section, PaperReadContext context) =>
        section.Items.OfType<PaperArticle>()
            .Select(story => new PaperCandidate("library1", story, JsonSerializer.SerializeToElement(new { story.Text })));
}
