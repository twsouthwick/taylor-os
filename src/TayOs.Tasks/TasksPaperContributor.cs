using System.Globalization;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Papers;
using TayOs.Services;
using TayOs.Today;

namespace TayOs.Tasks;

internal sealed class TasksPaperContributor : ITodayPaperContributor
{
    private const int MaxTasks = 4;
    private TaskSourceKey[] _includedSources = [];
    private ITayOsUser? _user;

    public PaperSectionDescriptor Section => new("tasks", "Tasks", 40, KeepAll: true,
        Display: new("Tasks", "Due today or overdue", "Tasks", "No overdue tasks or tasks due today."));

    // Task titles and attribution are for the saved edition, never the model.
    public IEnumerable<PaperCandidate> Candidates(PaperSection<PaperStory> section, PaperReadContext context) => [];

    public async Task<PaperSection<PaperStory>> ReadAsync(PaperReadContext context, CancellationToken ct)
    {
        _includedSources = [];
        var user = context.User ?? throw new InvalidOperationException("Reading Tasks for the paper requires its user.");
        _user = user;
        var sources = (await user.Tasks.Snapshots.ReadAsync(ct)).Where(source => source.CanArchive).ToArray();
        if (sources.Length == 0)
            return new([], [new(PaperSourceState.Disabled, "Tasks are disabled. Connect an account with Tasks access.")]);

        var notices = new List<PaperSourceNotice>();
        if (user.Features.Get<IConnectedAccountAccessGaps>() is { } accessGaps && (await accessGaps.ReadMissingAsync(TasksAccountAccess.Read, ct)).Count > 0)
            notices.Add(new(PaperSourceState.Missing, "Tasks access is missing for some accounts."));

        var readable = sources.Where(source => source.LastGoodAt is not null &&
            source.Status is TaskSourceStatus.Fresh or TaskSourceStatus.Stale or TaskSourceStatus.OutcomeUnconfirmed).ToArray();
        if (readable.Length == 0)
        {
            notices.Add(new(PaperSourceState.Failed, "Tasks are unavailable. Refresh your tasks or check account access."));
            return new([], notices);
        }

        if (readable.Length < sources.Length)
            notices.Add(new(PaperSourceState.Failed, "Saved tasks are unavailable for some accounts."));
        if (readable.Any(source => source.Status != TaskSourceStatus.Fresh))
            notices.Add(new(PaperSourceState.Stale, "Some tasks may be out of date."));

        var today = context.Date;
        var due = readable.SelectMany(source => source.Lists.SelectMany(list => list.Items
                .Where(task => !task.IsCompleted && task.Fields.Due is not null)
                .Select(task => (source, list.List, task, Date: task.Fields.Due!.Value.InTimeZone(context.Zone)))))
            .Where(row => row.Date <= today)
            .OrderBy(row => row.Date)
            .ThenBy(row => row.task.Fields.Due is TimedDue timed ? timed.At : DateTimeOffset.MaxValue)
            .ThenBy(row => row.task.Fields.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.List.Key.AccountAlias, StringComparer.Ordinal)
            .ThenBy(row => row.List.Key.ListId, StringComparer.Ordinal)
            .ThenBy(row => row.task.Key.TaskId, StringComparer.Ordinal)
            .ToArray();
        _includedSources = due.Select(row => row.source.Source).Distinct().ToArray();

        return new(due.Take(MaxTasks).Select(row =>
        {
            var when = row.Date < today ? $"Overdue ({row.Date.ToString("MMM d", CultureInfo.CurrentCulture)})" : "Due today";
            return (PaperStory)new PaperArticle(Compact(row.task.Fields.Title, 80),
                $"{when} · {Compact(row.source.DisplayName, 40)} · {Compact(row.List.Name, 40)}")
            {
                SourceAccount = row.List.Key.AccountAlias
            };
        }).ToArray(), notices) { MoreCount = Math.Max(0, due.Length - MaxTasks) };
    }

    public async Task<bool> HasAccessAsync(IReadOnlyList<PaperStory> stories, CancellationToken ct)
    {
        if (stories.Count == 0)
            return true;
        if (_includedSources.Length == 0 || _user is not { } user)
            return false;

        foreach (var source in _includedSources)
            if (await user.ReadAccountRevisionAsync<ITaskReadFeature>(source.AccountAlias, ct) != source.Revision)
                return false;
        return true;
    }

    private static string Compact(string text, int limit)
    {
        var compact = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (compact.Length <= limit)
            return compact;
        var end = char.IsHighSurrogate(compact[limit - 1]) ? limit - 1 : limit;
        return compact[..end] + "…";
    }
}
