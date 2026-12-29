using System.Text.Json;
using TayOs.Models;

namespace TayOs.Agents;

internal static class AgentRunTree
{
    internal sealed record Unreadable : IWorkItemProgressDetail;

    internal static WorkItemProgress ProjectProgress(WorkItemProgress work, JobResult? result)
    {
        if (work.Status is WorkItemStatus.Queued or WorkItemStatus.Completed || result is null)
        {
            return work;
        }

        try
        {
            // A retry copies its original job's result, so only a marker naming this job and attempt identifies its progress.
            if (result.GetSection<AgentRunStepProgress[]>(AgentRunTurns.ProgressSection) is { } steps
                && result.GetSection<AgentRunAttempt>(AgentRunTurns.AttemptSection) is { } attempt)
            {
                return work with { Detail = new AgentRunCheckpoint(attempt.JobId, attempt.Number,
                    [.. steps.Select(step => step with { ToolCalls = 0 })]) };
            }
        }
        catch (JsonException)
        {
            return work with { Detail = new Unreadable() };
        }
        return work;
    }

    internal static AgentRunNode Build(AgentRunSummary run, AgentDefinitionSnapshot? definition,
        AgentRunStepProgress[] progress, AgentRunStep[] steps, string? error = null)
    {
        var live = run.Status is WorkItemStatus.Queued or WorkItemStatus.Running;
        var subagentFailure = run.Status == WorkItemStatus.Failed && error?.StartsWith("agent_subagent_", StringComparison.Ordinal) == true;
        var working = run.Status == WorkItemStatus.Running
            ? progress.LastOrDefault(step => step.Status == AgentRunStepStatus.Running)?.Path ?? AgentSubagents.RootPath
            : null;
        var current = progress.ToLookup(step => step.Path, StringComparer.Ordinal);
        var final = steps.ToLookup(step => step.Progress.Path, StringComparer.Ordinal);
        var nextId = 0;
        return Node(definition, AgentSubagents.RootPath);

        AgentRunNode Node(AgentDefinitionSnapshot? snapshot, string path)
        {
            var root = path == AgentSubagents.RootPath;
            var id = nextId++;
            AgentRunCall[] calls = run.Status == WorkItemStatus.Completed
                ? [.. final[path].Select(step => Call(step.Progress) with
                    { Sources = step.Sources, OutputExcerpt = AiJobReplies.Clean(step.OutputExcerpt, AgentRunTurns.MaxExcerptLength) })]
                : [.. current[path].Select(Call)];
            var status = root ? run.Status switch
            {
                WorkItemStatus.Queued => AgentRunCallStatus.Queued,
                WorkItemStatus.Running => AgentRunCallStatus.Running,
                WorkItemStatus.Completed => AgentRunCallStatus.Completed,
                WorkItemStatus.Cancelled => AgentRunCallStatus.Cancelled,
                _ => AgentRunCallStatus.Failed
            } : calls.LastOrDefault()?.Status ?? (run.Status == WorkItemStatus.Queued
                ? AgentRunCallStatus.Queued : AgentRunCallStatus.NotCalled);
            // Admission and final authorization failures may name a pinned node outside an active call.
            if (subagentFailure && run.Message.StartsWith(AgentRunTurns.SubagentErrorLabel(path) + " ", StringComparison.Ordinal))
            {
                status = AgentRunCallStatus.Failed;
            }
            if (root && calls.Length == 0 && run.StartedAt is not null && status != AgentRunCallStatus.Queued)
            {
                calls = [new(status, run.StartedAt, run.CompletedAt, null)];
            }
            return new(id, snapshot?.PrivateTitle ?? snapshot?.BuiltInTitle ?? snapshot?.Id ?? run.Definition ?? "Unknown agent",
                snapshot?.PrivateTitle is null, snapshot?.Revision ?? run.Revision, status)
            {
                Working = path == working,
                Calls = calls,
                Children = snapshot is null ? [] : [.. snapshot.Subagents.Select(child =>
                    Node(child.Definition, AgentSubagents.ChildPath(path, child.FunctionName)))]
            };
        }

        AgentRunCall Call(AgentRunStepProgress step)
        {
            var status = step.Status switch
            {
                AgentRunStepStatus.Completed => AgentRunCallStatus.Completed,
                AgentRunStepStatus.Failed => AgentRunCallStatus.Failed,
                _ when live => AgentRunCallStatus.Running,
                _ when run.Status == WorkItemStatus.Cancelled => AgentRunCallStatus.Cancelled,
                _ => AgentRunCallStatus.Failed
            };
            return new(status, step.StartedAt, step.CompletedAt ?? (status is AgentRunCallStatus.Failed or AgentRunCallStatus.Cancelled
                ? run.CompletedAt : null), step.SourcesRead)
            {
                ToolCalls = run.Status == WorkItemStatus.Completed ? step.ToolCalls : null
            };
        }
    }
}
