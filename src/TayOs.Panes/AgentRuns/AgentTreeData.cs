using Microsoft.AspNetCore.Components;
using TayOs.Models;

namespace TayOs.Components.Panes.AgentRuns;

/// <param name="Id">Identifies the tree. A new ID resets which nodes are collapsed and focused.</param>
/// <param name="Label">The accessible name and heading of the tree.</param>
public sealed record AgentTreeData(string Id, string Label, AgentTreeNode Root)
{
    /// <summary>Opens the editor of the private agent with the given ID, which holds the pin of a node that needs attention.</summary>
    public EventCallback<Guid> OnEdit { get; init; }
    public EventCallback<string> OnSelect { get; init; }
    public string? Selected { get; init; }
    public string? WorkingTitle { get; init; }
}

/// <param name="Key">Unique within the tree and stable across reloads, such as the path of function names from the root.</param>
/// <param name="Revision">The pinned revision or version, as shown to the owner.</param>
public sealed record AgentTreeNode(string Key, string Title, bool BuiltIn, string Revision, AgentSubagentStatus Status)
{
    public AgentRunNode? Run { get; init; }

    public IReadOnlyList<string> Sources { get; init; } = [];

    /// <summary>Why the node needs review or has an update. Null for a current node.</summary>
    public string? Reason { get; init; }

    /// <summary>
    /// The private agent that holds this node's pin, which is its direct parent, and where the pin is updated,
    /// replaced or removed. Null for the root, or when that agent is archived or not in the catalog.
    /// </summary>
    public Guid? Editor { get; init; }

    public IReadOnlyList<AgentTreeNode> Children { get; init; } = [];
}

/// <summary>Builds agent trees from the agent catalog, so every view describes subagents the same way.</summary>
public static class AgentTrees
{
    /// <param name="agents">The owner's private agents, which decide whose editors can be opened.</param>
    public static AgentTreeData ForPrivate(PrivateAgentCard card, IEnumerable<PrivateAgentCard> agents)
    {
        var draft = card.Draft;
        var editable = agents.Where(agent => !agent.Archived && agent.Draft.Id is not null)
            .Select(agent => agent.Draft.Id!.Value).ToHashSet();
        var sources = card.ApprovalNodes
            .GroupBy(node => node.Path, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => Labels(group.First().Sources), StringComparer.Ordinal);
        // Approval nodes start with the root, and each child's path appends its function name to its parent's.
        var rootPath = card.ApprovalNodes.FirstOrDefault()?.Path ?? "root";
        var reason = NeedsReview(card.Subagents);
        var rootEditor = !card.Archived && draft.Id is { } id && editable.Contains(id) ? id : (Guid?)null;
        var root = new AgentTreeNode(rootPath, draft.Title, false, $"Revision {draft.Revision}",
            reason is null ? AgentSubagentStatus.Current : AgentSubagentStatus.NeedsReview)
        {
            Sources = sources.GetValueOrDefault(rootPath) ?? [],
            Reason = reason,
            Children = [.. card.Subagents.Select(child => Subagent(child, $"{rootPath}/{child.Reference.FunctionName}", rootEditor, sources, editable))],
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

    private static AgentTreeNode Subagent(AgentSubagentState state, string path, Guid? editor,
        IReadOnlyDictionary<string, IReadOnlyList<string>> sources, IReadOnlySet<Guid> editable)
    {
        var reference = state.Reference;
        var builtIn = reference.BuiltInFingerprint is not null;
        var reasons = new List<string>();
        // A problem with this pin itself comes first, because fixing its subagents won't make it usable.
        if (state.Unavailable)
        {
            reasons.Add(builtIn
                ? $"Built-in version {reference.Revision} is no longer installed or has changed. Replace or remove it."
                : "This agent is archived or its pinned revision is unavailable. Replace or remove it.");
        }
        else if (state.Status == AgentSubagentStatus.UpdateAvailable)
        {
            reasons.Add(builtIn
                ? "A newer version of this agent is installed. Runs keep using the pinned version until you update it."
                : "A newer revision of this agent is saved. Runs keep using the pinned revision until you update it.");
        }
        if (NeedsReview(state.Subagents) is { } nested)
        {
            reasons.Add(nested);
        }
        var holds = !builtIn && !state.Unavailable && PrivateId(reference.AgentId) is { } id && editable.Contains(id) ? id : (Guid?)null;
        return new(path, state.Title ?? $"Unavailable agent ({reference.FunctionName})", builtIn,
            builtIn ? $"Version {reference.Revision}" : $"Revision {reference.Revision}", state.Status)
        {
            Sources = sources.GetValueOrDefault(path) ?? [],
            Reason = reasons.Count == 0 ? null : string.Join(" ", reasons),
            Editor = editor,
            Children = [.. state.Subagents.Select(child => Subagent(child, $"{path}/{child.Reference.FunctionName}", holds, sources, editable))],
        };
    }

    /// <summary>
    /// Needs review passes up through every parent to the root. An update shows only on the pin with a newer revision,
    /// because only the agent that holds it can update it.
    /// </summary>
    private static string? NeedsReview(IReadOnlyList<AgentSubagentState> pins) =>
        pins.Any(pin => pin.Status == AgentSubagentStatus.NeedsReview)
            ? "A subagent needs review. This agent can't run until it's updated, replaced or removed."
            : null;

    private static Guid? PrivateId(string agentId) =>
        agentId.StartsWith("private:", StringComparison.Ordinal) && Guid.TryParse(agentId.AsSpan("private:".Length), out var id) ? id : null;

    private static IReadOnlyList<string> Labels(IReadOnlyList<AgentSelectedSource> sources) =>
        [.. sources.Select(source => $"{source.ToolLabel}: {source.Label}")];
}
