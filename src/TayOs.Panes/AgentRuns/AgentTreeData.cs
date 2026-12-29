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
        var (status, reasons) = Pins(card.Subagents);
        var root = new AgentTreeNode(rootPath, draft.Title, false, $"Revision {draft.Revision}", status)
        {
            Sources = sources.GetValueOrDefault(rootPath) ?? [],
            Reason = Join(reasons),
            Children = [.. card.Subagents.Select(child => Subagent(child, $"{rootPath}/{child.Reference.FunctionName}", sources))],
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
        var (pinStatus, reasons) = Pins(state.Subagents);
        // A problem with this pin itself comes first, because fixing its subagents won't make it usable.
        if (state.Unavailable)
        {
            reasons.Insert(0, builtIn
                ? $"Built-in version {reference.Revision} is no longer installed or has changed. Replace or remove it."
                : "This agent is archived or its pinned revision is unavailable. Replace or remove it.");
        }
        if (state.Status == AgentSubagentStatus.UpdateAvailable)
        {
            reasons.Insert(0, "A newer revision of this agent is saved. Runs keep using the pinned revision until you update it.");
        }
        var status = state.Status == AgentSubagentStatus.NeedsReview ? AgentSubagentStatus.NeedsReview
            : state.Status == AgentSubagentStatus.UpdateAvailable ? AgentSubagentStatus.UpdateAvailable
            : pinStatus;
        return new(path, state.Title ?? $"Unavailable agent ({reference.FunctionName})", builtIn,
            builtIn ? $"Version {reference.Revision}" : $"Revision {reference.Revision}", status)
        {
            Sources = sources.GetValueOrDefault(path) ?? [],
            Reason = Join(reasons),
            Children = [.. state.Subagents.Select(child => Subagent(child, $"{path}/{child.Reference.FunctionName}", sources))],
        };
    }

    /// <summary>
    /// What an agent's own pins need: review when any of them does, or an update when any of them has a newer revision.
    /// Updates don't roll up further, because only the agent that owns an outdated pin can update it.
    /// </summary>
    private static (AgentSubagentStatus Status, List<string> Reasons) Pins(IReadOnlyList<AgentSubagentState> pins)
    {
        var reasons = new List<string>();
        var status = AgentSubagentStatus.Current;
        if (pins.Any(pin => pin.Status == AgentSubagentStatus.NeedsReview))
        {
            status = AgentSubagentStatus.NeedsReview;
            reasons.Add("A subagent needs review. This agent can't run until it's updated, replaced or removed.");
        }
        if (pins.Any(pin => pin.Status == AgentSubagentStatus.UpdateAvailable))
        {
            status = status == AgentSubagentStatus.Current ? AgentSubagentStatus.UpdateAvailable : status;
            reasons.Add("A subagent has a newer revision. Runs keep using the pinned revision until you update it.");
        }
        return (status, reasons);
    }

    private static string? Join(List<string> reasons) => reasons.Count == 0 ? null : string.Join(" ", reasons);

    private static IReadOnlyList<string> Labels(IReadOnlyList<AgentSelectedSource> sources) =>
        [.. sources.Select(source => $"{source.ToolLabel}: {source.Label}")];
}
