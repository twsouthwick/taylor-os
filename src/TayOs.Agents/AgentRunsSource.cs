using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Cards;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Agents;

internal sealed class AgentRunHistory(ITayOsUser user, IAgentRunRecordStore records,
    AgentWorkflows workflows, ILogger<AgentRunHistory> logger) : IAgentRunHistory
{
    private const int PageSize = 50;
    private const int CandidateBatch = 16;
    private SuccessLookup? _successLookup;

    public async Task<AgentRunPage> ListAsync(long? beforeSequence, CancellationToken ct)
    {
        var rows = await records.ListAsync(user, workflows.RunKinds, beforeSequence, PageSize + 1, ct);
        return new([.. rows.Take(PageSize).Select(job => Summarize(job, AgentRunStore.ReadInput(job.InputJson)))],
            rows.Count > PageSize ? rows[PageSize - 1].Sequence : null);
    }

    public async Task<AgentRunDetail?> ReadAsync(Guid id, CancellationToken ct)
    {
        if (await records.FindAsync(user, id, workflows.RunKinds, ct) is not { } current)
        {
            return null;
        }

        var input = AgentRunStore.ReadInput(current.InputJson);
        var summary = Summarize(current, input);
        var saved = current.Status == WorkItemStatus.Completed ? await ReadResultAsync(current, ct) : null;
        var tree = await ReadTreeAsync(current, input, summary, saved, ct);
        if (current.Status == WorkItemStatus.Completed)
        {
            return new(summary, Result(current, saved, summary.Revision ?? "Unavailable"), null) { Tree = tree };
        }

        var previous = current.Kind != AgentJobKinds.Run
            ? await FindLastSuccessfulWorkflowAsync(current.Kind, ct)
            : input is null ? null : await FindLastSuccessfulAsync(input.Definition.Id, ct);
        return new(summary, null, previous) { Tree = tree };
    }

    private async Task<AgentRunNode> ReadTreeAsync(AgentRunRecord current, AgentRunInput? input, AgentRunSummary summary,
        SavedResult? saved, CancellationToken ct)
    {
        AgentRunStepProgress[]? progress = null;
        AgentRunStep[]? steps = null;
        if (current.Kind == AgentJobKinds.Run)
        {
            try
            {
                if (current.Status == WorkItemStatus.Completed)
                {
                    steps = saved?.Result?.GetSection<AgentRunStep[]>(AgentRunTurns.StepsSection);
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

    // The workflow's newest completed run, by queue order.
    private async Task<AgentRunResult?> FindLastSuccessfulWorkflowAsync(JobKind kind, CancellationToken ct)
    {
        long? cursor = null;
        while (true)
        {
            var page = await records.ListAsync(user, [kind], cursor, CandidateBatch, ct);
            if (page.FirstOrDefault(run => run.Status == WorkItemStatus.Completed) is { } run)
            {
                return Result(run, await ReadResultAsync(run, ct), WorkflowRevision(AgentRunStore.ReadInput(run.InputJson)));
            }
            if (page.Count < CandidateBatch)
            {
                return null;
            }
            cursor = page[^1].Sequence;
        }
    }

    private async Task<AgentRunResult?> FindLastSuccessfulAsync(string definitionId, CancellationToken ct)
    {
        // The ordered IDs invalidate both hits and misses on completion or pruning, without rereading snapshots or results.
        var candidates = (await records.ListCompletedAsync(user, AgentJobKinds.Run, ct)).ToArray();
        var lookup = _successLookup;
        if (lookup is null || lookup.DefinitionId != definitionId || !candidates.AsSpan().SequenceEqual(lookup.Candidates))
        {
            SuccessMatch? match = null;
            // Read the newest candidates in small batches, so a recent match doesn't decrypt the whole history.
            foreach (var batch in candidates.Chunk(CandidateBatch))
            {
                var order = batch.Select((id, index) => (id, index)).ToDictionary(pair => pair.id, pair => pair.index);
                match = (await records.ReadAsync(user, batch, ct)).OrderBy(run => order[run.Id])
                    .Select(run => (run.Id, Definition: AgentRunStore.ReadInput(run.InputJson)?.Definition))
                    .Where(run => run.Definition?.Id == definitionId)
                    .Select(run => new SuccessMatch(run.Id, run.Definition!.Revision)).FirstOrDefault();
                if (match is not null)
                {
                    break;
                }
            }
            _successLookup = lookup = new(definitionId, candidates, match);
        }

        return lookup.Match is { } found
            && await records.FindAsync(user, found.Id, [AgentJobKinds.Run], ct) is { Status: WorkItemStatus.Completed } job
            ? Result(job, await ReadResultAsync(job, ct), found.Revision)
            : null;
    }

    public async Task<bool> CancelAsync(Guid id, CancellationToken ct) =>
        await records.FindAsync(user, id, workflows.RunKinds, ct) is not null && await user.Jobs.CancelAsync(id.ToString(), ct);

    // A result that can't be read, or whose JSON is invalid, is null; the caller shows the run without it.
    private async Task<SavedResult> ReadResultAsync(AgentRunRecord job, CancellationToken ct)
    {
        if (await records.ReadResultAsync(user, job.Id, ct) is not { } json)
        {
            return new(null);
        }
        try
        {
            return new(JsonSerializer.Deserialize<JobResult>(json));
        }
        catch (JsonException)
        {
            return new(null);
        }
    }

    private static string WorkflowRevision(AgentRunInput? input) => input?.Definition.Revision ?? "Unavailable";

    private AgentRunSummary Summarize(AgentRunRecord job, AgentRunInput? input) =>
        Summarize(job, input, job.Kind == AgentJobKinds.Run ? null : workflows.ForKind(job.Kind));

    private static AgentRunSummary Summarize(AgentRunRecord job, AgentRunInput? input, AgentWorkflow? workflow) => new(job.Id,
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

    private AgentRunResult Result(AgentRunRecord job, SavedResult? saved, string revision)
    {
        var unreadable = new AgentRunResult(revision, job.CompletedAt, null, []);
        try
        {
            if (saved?.Result is { } result)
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

    private (Card? Card, bool Unavailable) ReadCard(AgentRunRecord job, JobResult result)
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

    private sealed record SavedResult(JobResult? Result);
    private sealed record SuccessMatch(Guid Id, string Revision);
    private sealed record SuccessLookup(string DefinitionId, Guid[] Candidates, SuccessMatch? Match);
}
