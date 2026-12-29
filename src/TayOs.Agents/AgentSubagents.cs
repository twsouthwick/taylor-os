using System.Globalization;

namespace TayOs.Agents;

internal sealed record PinnedSubagent(string FunctionName, string Description, string AgentId, string Revision,
    string? BuiltInFingerprint, AgentRunToolSelection[] Tools)
{
    internal AgentSubagentDraft Draft() => new(FunctionName, Description, AgentId, Revision)
    {
        BuiltInFingerprint = BuiltInFingerprint,
        Sources = Tools.ToDictionary(tool => tool.Id, tool => AgentTargetValues.Value(tool.Target), StringComparer.Ordinal)
    };
}

internal sealed record AgentSubagentSnapshot(string FunctionName, string Description, AgentDefinitionSnapshot Definition);

internal sealed record AgentSourceSelectionNode(string Path, string Title, string Revision, AgentRunToolSelection[] Tools);

internal static class AgentSubagents
{
    internal const int MaxDepth = 5;
    internal const int MaxDirect = 5;
    internal const int MaxTotal = 16;
    internal const int MaxDescriptionLength = 512;
    internal const string RootPath = "root";

    internal const string UnavailableCode = "agent_subagent_unavailable";
    internal const string ExecutionUnavailableCode = "agent_subagents_unavailable";

    internal static JobFailedException Unavailable(string name, string reason) =>
        new(UnavailableCode, $"Subagent '{name}' {reason} Remove or replace its reference and try again.");

    internal static JobFailedException Invalid(string message) => new("agent_subagent_invalid", message);

    // Until delegation is available, a saved tree cannot run as a root-only agent.
    internal static void RequireExecutionAvailable(AgentDefinitionSnapshot definition)
    {
        if (definition.Subagents.Length != 0)
        {
            throw new JobFailedException(ExecutionUnavailableCode,
                "This agent has pinned subagents. Runs with subagents aren't supported yet.");
        }
    }

    internal static bool TryParsePrivatePin(string id, string revision, out (Guid Id, int Revision) key)
    {
        key = default;
        if (!SavedPrivateAgent.TryParseId(id, out var privateId)
            || !int.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            || version <= 0 || version.ToString(CultureInfo.InvariantCulture) != revision)
        {
            return false;
        }
        key = (privateId, version);
        return true;
    }

    internal static string? CheckLink(string? name, string? description, HashSet<string> names)
    {
        if (name is not { Length: > 0 and <= 64 } || !char.IsAsciiLetter(name[0])
            || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
        {
            return "Use a subagent function name of up to 64 letters, digits, underscores or hyphens, starting with a letter.";
        }
        if (!names.Add(name))
        {
            return $"The function name '{name}' is already used by a subagent or source tool on this agent.";
        }
        return AgentRunInput.IsReference(description, MaxDescriptionLength) ? null
            : $"Enter a description for '{name}' of at most {MaxDescriptionLength} characters without control characters.";
    }

    internal static HashSet<string> FunctionNames(IEnumerable<AgentRunToolSelection> tools) =>
        tools.Select(tool => tool.Id.Replace('.', '_')).ToHashSet(StringComparer.Ordinal);

    internal static string ChildPath(string parent, string functionName) => $"{parent}/{functionName}";

    internal static IEnumerable<(string Path, AgentDefinitionSnapshot Definition)> Nodes(this AgentDefinitionSnapshot definition,
        string path = RootPath)
    {
        yield return (path, definition);
        foreach (var child in definition.Subagents)
        {
            foreach (var node in child.Definition.Nodes(ChildPath(path, child.FunctionName)))
            {
                yield return node;
            }
        }
    }

    internal static IEnumerable<AgentSubagentSnapshot> Descendants(this AgentDefinitionSnapshot definition)
    {
        foreach (var child in definition.Subagents)
        {
            yield return child;
            foreach (var descendant in child.Definition.Descendants())
            {
                yield return descendant;
            }
        }
    }
}

internal sealed class PrivateAgentTree(BuiltInAgentCatalog builtIns, IReadOnlyDictionary<(Guid, int), SavedPrivateAgent> pins)
{
    internal AgentDefinitionSnapshot Resolve(SavedPrivateAgent root)
    {
        var path = new HashSet<string>(StringComparer.Ordinal) { root.Key };
        var count = 0;
        return ResolveNode(root, 0);

        AgentDefinitionSnapshot ResolveNode(SavedPrivateAgent agent, int depth)
        {
            var snapshot = agent.Snapshot();
            if (agent.Configuration.Subagents.Length > AgentSubagents.MaxDirect)
            {
                throw AgentSubagents.Invalid($"An agent can have at most {AgentSubagents.MaxDirect} direct subagents.");
            }
            var nodes = new List<AgentSubagentSnapshot>();
            var names = AgentSubagents.FunctionNames(snapshot.Tools);
            foreach (var pin in agent.Configuration.Subagents)
            {
                if (AgentSubagents.CheckLink(pin.FunctionName, pin.Description, names) is { } error)
                {
                    throw AgentSubagents.Invalid(error);
                }
                if (!path.Add(pin.AgentId))
                {
                    throw AgentSubagents.Invalid($"Subagent '{pin.FunctionName}' creates a cycle: an agent cannot reference itself, even through another revision or subagent.");
                }
                if (depth >= AgentSubagents.MaxDepth)
                {
                    throw AgentSubagents.Invalid($"Subagent '{pin.FunctionName}' exceeds the limit of {AgentSubagents.MaxDepth} levels below the root.");
                }
                if (++count > AgentSubagents.MaxTotal)
                {
                    throw AgentSubagents.Invalid($"Subagent '{pin.FunctionName}' exceeds the tree limit of {AgentSubagents.MaxTotal} subagents.");
                }

                var definition = pin.BuiltInFingerprint is null
                    ? FindPrivate(pin) is { Archived: false } target
                        ? ResolveNode(target, depth + 1)
                        : throw AgentSubagents.Unavailable(pin.FunctionName, "is archived or its pinned private revision is unavailable.")
                    : builtIns.ResolvePin(pin);
                nodes.Add(new(pin.FunctionName, pin.Description, definition));
                path.Remove(pin.AgentId);
            }
            return snapshot with { Subagents = [.. nodes] };
        }
    }

    internal (AgentSubagentState[] Subagents, AgentSourceSelectionNode[] SourceNodes) Describe(SavedPrivateAgent root)
    {
        var snapshot = root.Snapshot();
        var sources = new List<AgentSourceSelectionNode>
        {
            new(AgentSubagents.RootPath, root.Configuration.Title, snapshot.Revision, snapshot.Tools)
        };
        var children = DescribeChildren(root, AgentSubagents.RootPath, AgentSubagents.MaxDepth);
        return (children, [.. sources]);

        AgentSubagentState[] DescribeChildren(SavedPrivateAgent agent, string parent, int remainingDepth) => remainingDepth == 0 ? []
            : [.. agent.Configuration.Subagents.Select(pin => DescribePin(pin, AgentSubagents.ChildPath(parent, pin.FunctionName), remainingDepth - 1))];

        AgentSubagentState DescribePin(PinnedSubagent pin, string path, int remainingDepth)
        {
            if (pin.BuiltInFingerprint is not null)
            {
                var state = builtIns.DescribePin(pin);
                sources.Add(new(path, state.Title ?? pin.AgentId, pin.Revision, pin.Tools));
                return state;
            }
            var target = FindPrivate(pin);
            var title = target?.Configuration.Title;
            sources.Add(new(path, title ?? pin.AgentId, pin.Revision, target?.Snapshot().Tools ?? []));
            var children = target is null ? [] : DescribeChildren(target, path, remainingDepth);
            var unavailable = target is not { Archived: false };
            var status = unavailable || children.Any(child => child.Status == AgentSubagentStatus.NeedsReview)
                ? AgentSubagentStatus.NeedsReview
                : target!.CurrentRevision > target.Revision ? AgentSubagentStatus.UpdateAvailable : AgentSubagentStatus.Current;
            return new(pin.Draft(), title, status, children) { Unavailable = unavailable };
        }
    }

    internal bool References(SavedPrivateAgent root, string key) => References(root, key, AgentSubagents.MaxDepth);

    private bool References(SavedPrivateAgent agent, string key, int remainingDepth) => remainingDepth > 0
        && agent.Configuration.Subagents.Any(pin => pin.AgentId == key
            || (pin.BuiltInFingerprint is null && FindPrivate(pin) is { } target && References(target, key, remainingDepth - 1)));

    private SavedPrivateAgent? FindPrivate(PinnedSubagent pin) =>
        AgentSubagents.TryParsePrivatePin(pin.AgentId, pin.Revision, out var key) ? pins.GetValueOrDefault(key) : null;
}
