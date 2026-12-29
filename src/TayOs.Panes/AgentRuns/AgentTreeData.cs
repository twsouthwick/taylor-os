using Microsoft.AspNetCore.Components;
using TayOs.Models;

namespace TayOs.Components.Panes.AgentRuns;

/// <param name="Id">Identifies the tree. A new ID resets which nodes are collapsed and focused.</param>
/// <param name="Label">The accessible name and heading of the tree.</param>
public sealed record AgentTreeData(string Id, string Label, AgentTreeNode Root)
{
    /// <summary>Opens the editor where a node that needs attention can be updated, replaced or removed.</summary>
    public EventCallback OnEdit { get; init; }
}

/// <param name="Key">Unique within the tree and stable across reloads, such as the path of function names from the root.</param>
/// <param name="Revision">The pinned revision or version, as shown to the owner.</param>
public sealed record AgentTreeNode(string Key, string Title, bool BuiltIn, string Revision, AgentSubagentStatus Status)
{
    public IReadOnlyList<string> Sources { get; init; } = [];

    /// <summary>Why the node needs review or has an update. Null for a current node.</summary>
    public string? Reason { get; init; }

    public IReadOnlyList<AgentTreeNode> Children { get; init; } = [];
}

/// <summary>Builds agent trees from the agent catalog, so every view describes subagents the same way.</summary>
public static class AgentTrees
{
    public static AgentTreeData ForPrivate(PrivateAgentCard card)
    {
        var draft = card.Draft;
        var sources = card.ApprovalNodes
            .GroupBy(node => node.Path, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => Labels(group.First().Sources), StringComparer.Ordinal);
        // Approval nodes start with the root, and each child's path appends its function name to its parent's.
        var rootPath = card.ApprovalNodes.FirstOrDefault()?.Path ?? "root";
        var children = card.Subagents.Select(child => Subagent(child, $"{rootPath}/{child.Reference.FunctionName}", sources)).ToArray();
        var status = children.Any(child => child.Status == AgentSubagentStatus.NeedsReview) ? AgentSubagentStatus.NeedsReview
            : children.Any(child => child.Status == AgentSubagentStatus.UpdateAvailable) ? AgentSubagentStatus.UpdateAvailable
            : AgentSubagentStatus.Current;
        var root = new AgentTreeNode(rootPath, draft.Title, false, $"Revision {draft.Revision}", status)
        {
            Sources = sources.GetValueOrDefault(rootPath) ?? [],
            Reason = status switch
            {
                AgentSubagentStatus.NeedsReview => "A subagent needs review. This agent can't run until it's updated, replaced or removed.",
                AgentSubagentStatus.UpdateAvailable => "A subagent has a newer revision. Runs keep using the pinned revision until you update it.",
                _ => null,
            },
            Children = children,
        };
        return new($"private:{draft.Id}", $"Agent tree for {draft.Title}", root);
    }

    public static AgentTreeData ForBuiltIn(BuiltInAgentCard card, IReadOnlyDictionary<string, string> selections)
    {
        var sources = card.Sources.Select(source =>
        {
            var value = selections.GetValueOrDefault(source.Id);
            var label = string.IsNullOrEmpty(value) ? "Not selected"
                : source.IsNamed ? value
                : source.Options.FirstOrDefault(option => option.Value == value)?.Label ?? "Saved source unavailable";
            return $"{source.Label}: {label}";
        }).ToArray();
        var root = new AgentTreeNode(card.Id, card.Title, true, $"Version {card.Version}", AgentSubagentStatus.Current)
        {
            Sources = sources,
        };
        return new($"built-in:{card.Id}:{card.Version}", $"Agent tree for {card.Title}", root);
    }

    private static AgentTreeNode Subagent(AgentSubagentState state, string path,
        IReadOnlyDictionary<string, IReadOnlyList<string>> sources)
    {
        var reference = state.Reference;
        var builtIn = reference.BuiltInFingerprint is not null;
        var children = state.Subagents.Select(child => Subagent(child, $"{path}/{child.Reference.FunctionName}", sources)).ToArray();
        return new(path, state.Title ?? $"Unavailable agent ({reference.FunctionName})", builtIn,
            builtIn ? $"Version {reference.Revision}" : $"Revision {reference.Revision}", state.Status)
        {
            Sources = sources.GetValueOrDefault(path) ?? [],
            Reason = Reason(state, builtIn),
            Children = children,
        };
    }

    private static string? Reason(AgentSubagentState state, bool builtIn) => state.Status switch
    {
        AgentSubagentStatus.UpdateAvailable => "A newer revision of this agent is saved. Runs keep using the pinned revision until you update it.",
        AgentSubagentStatus.NeedsReview when builtIn =>
            $"Built-in version {state.Reference.Revision} is no longer installed or has changed. Replace or remove it.",
        AgentSubagentStatus.NeedsReview when state.Subagents.Any(child => child.Status == AgentSubagentStatus.NeedsReview) =>
            "One of its subagents needs review.",
        AgentSubagentStatus.NeedsReview => "This agent is archived or its pinned revision is unavailable. Replace or remove it.",
        _ => null,
    };

    private static IReadOnlyList<string> Labels(IReadOnlyList<AgentSelectedSource> sources) =>
        [.. sources.Select(source => $"{source.ToolLabel}: {source.Label}")];
}
