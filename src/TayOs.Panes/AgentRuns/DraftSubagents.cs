using System.Globalization;

namespace TayOs.Components.Panes.AgentRuns;

internal static class DraftSubagents
{
    internal static AgentSubagentDraft? PrivateTarget(PrivateAgentCard card) =>
        card is { Archived: false, Draft: { Id: { } id, Revision: { } revision } }
            ? new("", "", $"private:{id:N}", revision.ToString(CultureInfo.InvariantCulture)) : null;

    internal static AgentSubagentDraft? BuiltInTarget(BuiltInAgentCard card) =>
        card.Fingerprint is { } fingerprint
            ? new("", "", card.Id, card.Version) { BuiltInFingerprint = fingerprint } : null;

    internal static AgentSubagentDraft? FindUpdate(PrivateAgentsPage page, AgentSubagentDraft pin, BuiltInAgentCard? builtIn)
    {
        if (pin.BuiltInFingerprint is not null)
        {
            return builtIn?.UpdateVersion is { } version
                && page.BuiltInAgents.FirstOrDefault(card => card.Id == pin.AgentId && card.Version == version) is { } newer
                ? BuiltInTarget(newer) : null;
        }
        return FindPrivate(page, pin) is { } current && PrivateTarget(current) is { } target
            && int.TryParse(pin.Revision, NumberStyles.None, CultureInfo.InvariantCulture, out var pinnedRevision)
            && current.Draft.Revision > pinnedRevision ? target : null;
    }

    internal static AgentTreeData ForDraft(PrivateAgentsPage page, PrivateAgentDraft draft,
        IReadOnlyList<PrivateAgentCard>? priorCards = null)
    {
        var retained = priorCards ?? [];
        var saved = page.Agents.Concat(retained).FirstOrDefault(card => card.Draft.Id == draft.Id && card.Draft.Revision == draft.Revision);
        var savedCards = page.Agents.OrderByDescending(card => card == saved).ToArray();
        var trees = new Dictionary<PrivateAgentCard, AgentTreeNode>();
        var uniqueNames = draft.Subagents.GroupBy(pin => pin.FunctionName, StringComparer.Ordinal)
            .Where(group => group.Key.Length > 0 && group.Count() == 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var title = string.IsNullOrWhiteSpace(draft.Title) ? "Untitled private agent" : draft.Title;
        var children = draft.Subagents.Select((pin, index) => Describe(pin, index)).ToArray();
        var needsReview = children.Any(node => node.Status == AgentSubagentStatus.NeedsReview);
        var root = new AgentTreeNode("root", title, false, "Unsaved draft",
            needsReview ? AgentSubagentStatus.NeedsReview : AgentSubagentStatus.Current)
        {
            Children = children,
            Reason = needsReview ? "A subagent needs review before this draft can be saved." : null,
            Sources = [.. draft.Tools.Where(tool => !string.IsNullOrEmpty(tool.Source)).Select(tool =>
            {
                var choice = page.Tools.FirstOrDefault(candidate => candidate.Id == tool.Id);
                var label = choice?.IsNamed == true ? tool.Source
                    : choice?.Options.FirstOrDefault(option => option.Value == tool.Source)?.Label ?? "Saved source unavailable";
                return $"{choice?.Label ?? tool.Id}: {label}";
            })]
        };
        return new($"draft:{draft.Id}:{draft.Revision}", $"Draft agent tree for {title}", root);

        AgentTreeNode Describe(AgentSubagentDraft pin, int index)
        {
            var key = uniqueNames.Contains(pin.FunctionName) ? $"root/pin/{Uri.EscapeDataString(pin.FunctionName)}" : $"root/row/{index}";
            if (string.IsNullOrEmpty(pin.AgentId))
            {
                return new(key, "Choose an agent", false, "Not pinned", AgentSubagentStatus.Current);
            }
            var builtIn = pin.BuiltInFingerprint is not null;
            if (builtIn && page.BuiltInAgents.FirstOrDefault(card => card.Id == pin.AgentId && card.Version == pin.Revision
                && card.Fingerprint == pin.BuiltInFingerprint) is { } builtInCard)
            {
                return AgentTrees.ForBuiltIn(builtInCard, pin.Sources).Root with
                {
                    Key = key,
                    Status = builtInCard.UpdateVersion is null ? AgentSubagentStatus.Current : AgentSubagentStatus.UpdateAvailable,
                    Reason = builtInCard.UpdateVersion is { } version ? $"Version {version} is available. The draft still pins version {pin.Revision}." : null
                };
            }
            if (!builtIn && FindPrivate(page, pin) is { } privateCard && PrivateTarget(privateCard) is { } current
                && current.Revision == pin.Revision)
            {
                return Rebase(TreeFor(privateCard), key) with { Editor = draft.Id };
            }
            var previous = savedCards.Where(card => ContainsPin(card.Subagents, pin))
                .Select(card => Match(pin, card.Subagents, TreeFor(card).Children)).FirstOrDefault(node => node is not null);
            if (previous is null && !builtIn
                && retained.FirstOrDefault(card => PrivateTarget(card) is { } target && SameRevision(target, pin)) is { } exact)
            {
                var tree = TreeFor(exact);
                previous = Refresh(tree, pin, exact.Subagents);
            }
            if (previous is null && saved is not null && retained.Contains(saved)
                && Match(pin, saved.Subagents, TreeFor(saved).Children) is { } old
                && FindState(pin, saved.Subagents) is { } state)
            {
                previous = Refresh(old, pin, state.Subagents, state.Unavailable);
            }
            return previous is not null ? Rebase(previous, key) with { Editor = draft.Id }
                : new(key, "Unavailable agent", builtIn, $"{(builtIn ? "Version" : "Revision")} {pin.Revision}", AgentSubagentStatus.NeedsReview)
                {
                    Reason = "This pin is no longer available. Replace or remove it.",
                    Editor = draft.Id
                };
        }

        AgentTreeNode Refresh(AgentTreeNode node, AgentSubagentDraft reference, IReadOnlyList<AgentSubagentState> states,
            bool wasUnavailable = false)
        {
            var available = reference.BuiltInFingerprint is { } fingerprint
                ? page.BuiltInAgents.Any(card => card.Id == reference.AgentId && card.Version == reference.Revision
                    && card.Fingerprint == fingerprint)
                : !wasUnavailable && FindPrivate(page, reference) is not null;
            var children = node.Children.Select((child, index) =>
                Refresh(child, states[index].Reference, states[index].Subagents, states[index].Unavailable)).ToArray();
            var (status, reason) = !available ? (AgentSubagentStatus.NeedsReview, "This pin is no longer available. Replace or remove it.")
                : children.Any(child => child.Status == AgentSubagentStatus.NeedsReview)
                    ? (AgentSubagentStatus.NeedsReview, "A subagent needs review.")
                    : FindUpdate(page, reference, page.BuiltInAgents.FirstOrDefault(card =>
                        card.Id == reference.AgentId && card.Version == reference.Revision)) is not null
                        ? (AgentSubagentStatus.UpdateAvailable, "A newer revision or version is available. The draft keeps the pinned one until updated.")
                        : (AgentSubagentStatus.Current, null);
            return node with { Children = children, Status = status, Reason = reason };
        }

        AgentTreeNode TreeFor(PrivateAgentCard card)
        {
            if (!trees.TryGetValue(card, out var tree))
            {
                trees.Add(card, tree = AgentTrees.ForPrivate(card, page.Agents).Root);
            }
            return tree;
        }
    }

    private static AgentTreeNode? Match(AgentSubagentDraft pin, IReadOnlyList<AgentSubagentState> states, IReadOnlyList<AgentTreeNode> nodes)
    {
        for (var i = 0; i < states.Count; i++)
        {
            if (SameRevision(states[i].Reference, pin)) return nodes[i];
            if (Match(pin, states[i].Subagents, nodes[i].Children) is { } child) return child;
        }
        return null;
    }

    private static AgentTreeNode Rebase(AgentTreeNode node, string key) => node with
    {
        Key = key,
        Children = [.. node.Children.Select(child => Rebase(child, key + child.Key[node.Key.Length..]))]
    };

    private static bool ContainsPin(IReadOnlyList<AgentSubagentState> states, AgentSubagentDraft pin) =>
        FindState(pin, states) is not null;

    private static AgentSubagentState? FindState(AgentSubagentDraft pin, IReadOnlyList<AgentSubagentState> states) =>
        states.Select(state => SameRevision(state.Reference, pin) ? state : FindState(pin, state.Subagents))
            .FirstOrDefault(state => state is not null);

    private static bool SameRevision(AgentSubagentDraft previous, AgentSubagentDraft draft) =>
        previous.AgentId == draft.AgentId && previous.Revision == draft.Revision && previous.BuiltInFingerprint == draft.BuiltInFingerprint;

    private static PrivateAgentCard? FindPrivate(PrivateAgentsPage page, AgentSubagentDraft pin) =>
        pin.AgentId.StartsWith("private:", StringComparison.Ordinal) && Guid.TryParse(pin.AgentId.AsSpan("private:".Length), out var id)
            ? page.Agents.FirstOrDefault(card => card.Draft.Id == id && !card.Archived) : null;
}
