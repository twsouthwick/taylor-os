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

        if (input is not null)
        {
            // The definition ID lives in the protected snapshot. Walk successful runs newest first rather than exposing it in the queue payload.
            var successes = runs.Where(job => job.Status == WorkItemStatus.Completed)
                .OrderByDescending(job => job.CompletedAt).ThenByDescending(job => job.Sequence);
            await foreach (var candidate in successes.AsAsyncEnumerable().WithCancellation(ct))
            {
                if (AgentRunStore.ReadInput(candidate, protection)?.Definition is { } definition && definition.Id == input.Definition.Id)
                {
                    return new(summary, null, Result(candidate, definition.Revision));
                }
            }
        }

        return new(summary, null, null);
    }

    public async Task<bool> CancelAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        return await Runs(db).AnyAsync(job => job.Id == id, ct) && await jobs.CancelAsync(id.ToString(), ct);
    }

    private static IQueryable<Job> Runs(TayOsDbContext db) =>
        db.Jobs.AsNoTracking().Where(job => job.Kind == AgentRunService.Kind);

    private static AgentRunSummary Summarize(Job job, AgentRunInput? input) => new(job.Id, input?.Definition.Id,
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
                return new(revision, job.CompletedAt, CopilotReplies.Clean(text, AgentRunJobHandler.MaxOutputLength), sources);
            }
        }
        catch (JsonException)
        {
            // The optional attribution section can be unreadable even if the encrypted result itself was readable.
        }
        logger.LogWarning("The saved result for agent run {JobId} could not be read.", job.Id);
        return unreadable;
    }
}

internal static class AgentRunsPaneInputs
{
    extension(IServiceCollection services)
    {
        internal IServiceCollection AddAgentRunsPaneInputs()
        {
            services.TryAddScoped<IAgentRunsPaneSource, AgentRunsPaneSource>();
            return services;
        }
    }
}
