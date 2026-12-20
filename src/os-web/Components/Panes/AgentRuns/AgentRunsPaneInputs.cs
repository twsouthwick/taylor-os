using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.AgentRuns;

namespace TayOs.Components.Panes.AgentRuns;

internal sealed class AgentRunsPaneSource(IUserDbContextFactory contexts, ProtectedCache protection,
    IAgentOrchestratorService jobs, ILogger<AgentRunsPaneSource> logger) : IAgentRunsPaneSource
{
    private const int PageSize = 50;
    private SuccessLookup? _successLookup;

    public async Task<AgentRunPage> ListAsync(long? beforeSequence, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        var query = Runs(db);
        if (beforeSequence is { } cursor)
        {
            query = query.Where(job => job.Sequence < cursor);
        }
        var rows = await query.OrderByDescending(job => job.Sequence).Take(PageSize + 1).ToListAsync(ct);
        return new([.. rows.Take(PageSize).Select(job => Summarize(job, AgentRunStore.ReadInput(job, protection)))],
            rows.Count > PageSize ? rows[PageSize - 1].Sequence : null);
    }

    public async Task<AgentRunDetail?> ReadAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        var runs = Runs(db);
        if (await runs.SingleOrDefaultAsync(job => job.Id == id, ct) is not { } current)
        {
            return null;
        }

        var input = AgentRunStore.ReadInput(current, protection);
        var summary = Summarize(current, input);
        if (current.Status == WorkItemStatus.Completed)
        {
            return new(summary, Result(current, input?.Definition.Revision ?? "Unavailable"), null);
        }

        var previous = input is null ? null : await FindLastSuccessfulAsync(runs, input.Definition.Id, ct);
        return new(summary, null, previous);
    }

    private async Task<AgentRunResult?> FindLastSuccessfulAsync(IQueryable<Job> runs, string definitionId, CancellationToken ct)
    {
        var successes = runs.Where(job => job.Status == WorkItemStatus.Completed)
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
                    .Select(job => new { job.Id, job.OwnerId, job.ExecutionId, job.ProtectedInput });
                await foreach (var candidate in snapshots.AsAsyncEnumerable().WithCancellation(ct))
                {
                    if (AgentRunStore.ReadInput(candidate.OwnerId, candidate.ExecutionId, candidate.ProtectedInput, protection)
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
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        return await Runs(db).AnyAsync(job => job.Id == id, ct) && await jobs.CancelAsync(id.ToString(), ct);
    }

    private static IQueryable<Job> Runs(TayOsDbContext db) =>
        db.Jobs.AsNoTracking().Where(job => job.Kind == AgentRunService.Kind);

    private static AgentRunSummary Summarize(Job job, AgentRunInput? input) => new(job.Id,
        input?.Definition.PrivateTitle ?? input?.Definition.BuiltInTitle ?? input?.Definition.Id,
        input?.Definition.Revision, input?.Trigger switch
        {
            AgentRunTrigger.Manual => "Manual",
            AgentRunTrigger.Cron => "Scheduled",
            AgentRunTrigger.EntryPoint => "Dashboard",
            _ => null
        },
        job.Status, job.CreatedAt, job.StartedAt, job.UpdatedAt, job.CompletedAt, job.CancelRequested,
        job.Error == "handler_failed" ? "The run failed unexpectedly. Try again or ask the operator to check the job."
            : CopilotReplies.Clean(job.Message, 400));

    private AgentRunResult Result(Job job, string revision)
    {
        var unreadable = new AgentRunResult(revision, job.CompletedAt, null, []);
        try
        {
            if (protection.TryReadJobResult(job.ToSnapshot(), out var result)
                && result?.Summaries is [ { Value: { } text } ])
            {
                var sources = result.GetSection<AgentRunSource[]>(AgentRunJobHandler.SourcesSection) ?? [];
                return new(revision, job.CompletedAt, CopilotReplies.Clean(text, AgentRunJobHandler.MaxOutputLength), sources)
                {
                    SourceStatuses = result.GetSection<string[]>(AgentRunJobHandler.SourceStatusesSection) ?? []
                };
            }
        }
        catch (JsonException)
        {
            // The optional attribution section can be unreadable even if the encrypted result itself was readable.
        }
        logger.LogWarning("The saved result for agent run {JobId} could not be read.", job.Id);
        return unreadable;
    }

    private sealed record SuccessMatch(Guid Id, string Revision);
    private sealed record SuccessLookup(string DefinitionId, Guid[] Candidates, SuccessMatch? Match);
}

internal static class AgentRunsPaneInputs
{
    extension(IServiceCollection services)
    {
        internal IServiceCollection AddAgentRunsPaneInputs()
        {
            services.TryAddScoped<IAgentRunsPaneSource, AgentRunsPaneSource>();
            return services.AddBuiltInAgentsPaneInputs();
        }
    }
}
