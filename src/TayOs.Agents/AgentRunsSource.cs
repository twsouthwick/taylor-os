using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Cards;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Agents;

internal sealed class AgentRunHistory(ITayOsUser user, Func<IJobStateStore> jobStateStore,
    AgentWorkflows workflows, ILogger<AgentRunHistory> logger) : IAgentRunHistory
{
    private const int PageSize = 50;
    private IJobStateStore jobStates => jobStateStore();
    private SuccessLookup? _successLookup;

    public async Task<AgentRunPage> ListAsync(long? beforeSequence, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var query = Runs(db);
        if (beforeSequence is { } cursor)
        {
            query = query.Where(job => job.Sequence < cursor);
        }
        var rows = await query.OrderByDescending(job => job.Sequence).Take(PageSize + 1).ToListAsync(ct);
        return new([.. rows.Take(PageSize).Select(job => Summarize(job, AgentRunStore.ReadInput(job, jobStates)))],
            rows.Count > PageSize ? rows[PageSize - 1].Sequence : null);
    }

    public async Task<AgentRunDetail?> ReadAsync(Guid id, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var runs = Runs(db);
        if (await runs.SingleOrDefaultAsync(job => job.Id == id, ct) is not { } current)
        {
            return null;
        }

        var input = AgentRunStore.ReadInput(current, jobStates);
        var summary = Summarize(current, input);
        var tree = await ReadTreeAsync(current, input, summary, ct);
        if (current.Status == WorkItemStatus.Completed)
        {
            return new(summary, Result(current, summary.Revision ?? "Unavailable"), null) { Tree = tree };
        }

        var previous = current.Kind != AgentJobKinds.Run
            ? await FindLastSuccessfulWorkflowAsync(runs, current.Kind, ct)
            : input is null ? null : await FindLastSuccessfulAsync(runs, input.Definition.Id, ct);
        return new(summary, null, previous) { Tree = tree };
    }

    private async Task<AgentRunNode> ReadTreeAsync(JobState current, AgentRunInput? input, AgentRunSummary summary,
        CancellationToken ct)
    {
        AgentRunStepProgress[]? progress = null;
        AgentRunStep[]? steps = null;
        if (current.Kind == AgentJobKinds.Run)
        {
            try
            {
                if (current.Status == WorkItemStatus.Completed)
                {
                    if (jobStates.TryReadResult(current, out var result))
                    {
                        steps = result?.GetSection<AgentRunStep[]>(AgentRunTurns.StepsSection);
                    }
                }
                else if (input?.Definition.Subagents.Length > 0 &&
                         await user.Jobs.GetByIdAsync(current.Id.ToString(), ct) is { } work &&
                         work.Status == current.Status && work.UpdatedAt == current.UpdatedAt)
                {
                    if (work.Detail is AgentRunCheckpoint checkpoint && checkpoint.JobId == current.Id && checkpoint.Attempt == current.Attempts)
                    {
                        progress = checkpoint.Steps;
                    }
                    else if (work.Detail is AgentRunTree.Unreadable)
                    {
                        logger.LogWarning("The saved progress for agent run {JobId} could not be read.", current.Id);
                    }
                }
            }
            catch (JsonException)
            {
                logger.LogWarning("The saved call details for agent run {JobId} could not be read.", current.Id);
            }
        }
        return AgentRunTree.Build(summary, input?.Definition, progress ?? [], steps ?? [], current.Error);
    }

    private async Task<AgentRunResult?> FindLastSuccessfulWorkflowAsync(IQueryable<JobState> runs, JobKind kind,
        CancellationToken ct) =>
        await runs.Where(job => job.Kind == kind && job.Status == WorkItemStatus.Completed)
            .OrderByDescending(job => job.Sequence).FirstOrDefaultAsync(ct) is { } run
                ? Result(run, WorkflowRevision(AgentRunStore.ReadInput(run, jobStates))) : null;

    private async Task<AgentRunResult?> FindLastSuccessfulAsync(IQueryable<JobState> runs, string definitionId, CancellationToken ct)
    {
        var successes = runs.Where(job => job.Kind == AgentJobKinds.Run && job.Status == WorkItemStatus.Completed)
            .OrderByDescending(job => job.CompletedAt).ThenByDescending(job => job.Sequence);
        // The ordered IDs invalidate both hits and misses on completion or pruning, without rereading snapshots or results.
        var candidates = await successes.Select(job => job.Id).ToArrayAsync(ct);
        var lookup = _successLookup;
        if (lookup is null || lookup.DefinitionId != definitionId || !candidates.AsSpan().SequenceEqual(lookup.Candidates))
        {
            SuccessMatch? match = null;
            if (candidates.Length > 0)
            {
                var snapshots = successes.Where(job => candidates.Contains(job.Id))
                    .Select(job => new JobState
                    {
                        Id = job.Id, OwnerId = job.OwnerId, ExecutionId = job.ExecutionId, ProtectedInput = job.ProtectedInput
                    });
                await foreach (var candidate in snapshots.AsAsyncEnumerable().WithCancellation(ct))
                {
                    if (AgentRunStore.ReadInput(candidate, jobStates)
                        ?.Definition is { } definition && definition.Id == definitionId)
                    {
                        match = new(candidate.Id, definition.Revision);
                        break;
                    }
                }
            }
            _successLookup = lookup = new(definitionId, candidates, match);
        }

        return lookup.Match is { } found && await successes.FirstOrDefaultAsync(job => job.Id == found.Id, ct) is { } job
            ? Result(job, found.Revision)
            : null;
    }

    public async Task<bool> CancelAsync(Guid id, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await Runs(db).AnyAsync(job => job.Id == id, ct) && await user.Jobs.CancelAsync(id.ToString(), ct);
    }

    private IQueryable<JobState> Runs(TayOsDbContextBase db)
    {
        var kinds = workflows.RunKinds;
        return jobStates.Query(db).Where(job => kinds.Contains(job.Kind));
    }

    private static string WorkflowRevision(AgentRunInput? input) => input?.Definition.Revision ?? "Unavailable";

    private AgentRunSummary Summarize(JobState job, AgentRunInput? input) =>
        Summarize(job, input, job.Kind == AgentJobKinds.Run ? null : workflows.ForKind(job.Kind));

    private static AgentRunSummary Summarize(JobState job, AgentRunInput? input, AgentWorkflow? workflow) => new(job.Id,
        input?.Definition.PrivateTitle ?? input?.Definition.BuiltInTitle ?? input?.Definition.Id
            ?? workflow?.Definition.Title,
        workflow is not null ? WorkflowRevision(input) : input?.Definition.Revision, input?.Trigger switch
        {
            AgentRunTrigger.Manual => "Manual",
            AgentRunTrigger.Cron => "Scheduled",
            AgentRunTrigger.EntryPoint => "Dashboard",
            _ => null
        },
        job.Status, job.CreatedAt, job.StartedAt, job.UpdatedAt, job.CompletedAt, job.CancelRequested,
        job.Error == "handler_failed" ? "The run failed unexpectedly. Try again or ask the operator to check the job."
            : AiJobReplies.Clean(job.Message, 400));

    private AgentRunResult Result(JobState job, string revision)
    {
        var unreadable = new AgentRunResult(revision, job.CompletedAt, null, []);
        try
        {
            if (jobStates.TryReadResult(job, out var result))
            {
                if (job.Kind != AgentJobKinds.Run && workflows.ForKind(job.Kind)?.ResultProjector is { } project)
                {
                    if (result is not null && project(result, job.Message) is { } projected)
                    {
                        return new(revision, job.CompletedAt,
                            AiJobReplies.Clean(projected.Text, AgentRunJobHandler.MaxOutputLength), projected.Sources)
                        {
                            SourceStatuses = projected.SourceStatuses
                        };
                    }
                }
                else if (result?.Summaries is [ { Value: { } textSummary } ])
                {
                    var sources = result.GetSection<SourceAttribution[]>(AgentRunJobHandler.SourcesSection) ?? [];
                    var card = ReadCard(job, result);
                    return new(revision, job.CompletedAt, AiJobReplies.Clean(textSummary, AgentRunJobHandler.MaxOutputLength), sources)
                    {
                        SourceStatuses = result.GetSection<string[]>(AgentRunJobHandler.SourceStatusesSection) ?? [],
                        Card = card.Card,
                        CardUnavailable = card.Unavailable
                    };
                }
            }
        }
        catch (JsonException)
        {
            // The optional attribution section can be unreadable even if the encrypted result itself was readable.
        }
        logger.LogWarning("The saved result for agent run {JobId} could not be read.", job.Id);
        return unreadable;
    }

    private (Card? Card, bool Unavailable) ReadCard(JobState job, JobResult result)
    {
        if (result.Sections?.ContainsKey(AgentRunCards.Section) != true)
        {
            return (null, false);
        }
        try
        {
            // Validate again on read; the saved JSON is only shown through the parser.
            if (result.GetSection<AgentRunCard>(AgentRunCards.Section)?.Json is { } json && AgentRunCards.Accept(json) is { } card)
            {
                return (card, false);
            }
        }
        catch (JsonException)
        {
            logger.LogWarning("The saved card for agent run {JobId} could not be read.", job.Id);
        }
        return (null, true);
    }

    private sealed record SuccessMatch(Guid Id, string Revision);
    private sealed record SuccessLookup(string DefinitionId, Guid[] Candidates, SuccessMatch? Match);
}
