using System.Text.Json;
using TayOs.Papers;
using TayOs.Services.News;
using TayOs.Today;
using static TayOs.Today.PaperSourceState;

namespace TayOs.News;

internal sealed class NewsPaperContributor(ITransientFailureDetector transient, ILogger<NewsPaperContributor> logger) : ITodayPaperContributor
{
    public PaperSectionDescriptor Section => new("news", "News", 30, PaperSectionPresentation.Reports,
        Display: new("Worth reading", "From your feeds", "News", "No saved stories match your News preferences.",
            "Copilot didn't choose any feed stories for this edition.", "news", "Open News")
        {
            PrintStorySingular = "feed story",
            PrintStoryPlural = "feed stories",
        });

    public int? LeadRank(PaperStory story, PaperReadContext context) => 2;

    public IEnumerable<PaperCandidate> Candidates(PaperSection<PaperStory> section, PaperReadContext context) =>
        section.Items.Cast<PaperReport>().Select((item, i) => new PaperCandidate($"n{i + 1}", item,
            JsonSerializer.SerializeToElement(new
            {
                kind = "news",
                statements = item.Statements.Take(3).Select(statement => statement.Text).ToArray(),
                publishers = item.Sources.Select(source => source.Publisher).Distinct(StringComparer.Ordinal).ToArray(),
                conflictingReports = item.ConflictingReports
            })));

    public async Task<PaperSection<PaperStory>> ReadAsync(PaperReadContext context, CancellationToken ct)
    {
        var now = context.Now;
        var user = context.User ?? throw new InvalidOperationException("Reading News for the paper requires its user.");
        var news = user.News;

        var digest = await news.GroupedDigest.ReadLatestAsync(ct);
        var notes = new List<PaperSourceNotice>();
        var terminal = await ReadJobStatusesAsync(user.JobStates,
            NewsJobKinds.DigestNews, "News digest", notes, ct);
        if (LatestUnsuccessful(terminal))
            notes.Add(new(Failed, "The latest News digest did not complete."));
        if (digest is null)
            return new([], [.. notes, new(Missing, "There is no saved News digest.")]);
        if (now - digest.WindowEndUtc >= TimeSpan.FromHours(24))
            notes.Add(new(Stale, "The saved News digest window ended at least a day ago."));

        var ranking = NewsPreferences.Rank(digest, await news.Preferences.ListAsync(ct));
        var stories = ranking.Developments.Select(item => item.Development)
            .Select(item => new PaperReport(item.Statements.Where(statement => !string.IsNullOrWhiteSpace(statement.Text))
                .Select(statement => new PaperStatement(statement.Text, statement.ArticleIds)).ToArray(),
                item.Sources.Select(source => new PaperCitation(source.Id, source.Url, source.Publisher, source.ExcerptOnly)).ToArray(),
                item.ConflictingReports))
            .Where(story => story.Statements.Count > 0).Take(5).Cast<PaperStory>().ToArray();
        return new(stories, notes);
    }

    private async Task<IReadOnlyList<JobSourceStatus>> ReadJobStatusesAsync(IJobStateStore jobStates, JobKind kind, string source,
        List<PaperSourceNotice> notes, CancellationToken ct)
    {
        try
        {
            return await jobStates.ReadLatestTerminalStatusesAsync(kind, ct);
        }
        catch (Exception ex) when (PaperReadFailures.IsUnavailable(transient, ex))
        {
            LogUnavailable($"{source} status", ex);
            notes.Add(new(Failed, $"{source} status could not be loaded."));
            return [];
        }
    }

    private void LogUnavailable(string source, Exception ex) =>
        logger.LogWarning("The Today Paper could not read {Source} ({FailureType}).", source, ex.GetType().Name);

    private static bool LatestUnsuccessful(IReadOnlyList<JobSourceStatus> jobs, string? alias = null) =>
        jobs.Any(job => job.ConnectionAlias == alias
            && job.Status is WorkItemStatus.Failed or WorkItemStatus.Reconnect or WorkItemStatus.Cancelled);
}
