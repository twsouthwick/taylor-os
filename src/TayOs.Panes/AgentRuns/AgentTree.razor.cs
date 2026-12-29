using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using TayOs.Components.Panes.Layout;
using TayOs.Models;

namespace TayOs.Components.Panes.AgentRuns;

/// <summary>
/// Shows an agent and its subagents as an accessible tree. It keeps only view state: which nodes are collapsed and which
/// node has keyboard focus.
/// </summary>
public partial class AgentTree
{
    [Inject] private IJSRuntime JS { get; set; } = default!;

    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
    private readonly string _prefix = $"agent-tree-{Guid.NewGuid():N}";
    private ElementReference _tree;
    private IJSObjectReference? _module;
    private string? _treeId;
    private string? _selected;
    private string? _active;
    private bool _focusPending;
    private bool _disposed;

    protected override void OnParametersSet()
    {
        if (_treeId != Model.Id)
        {
            _treeId = Model.Id;
            _collapsed.Clear();
            _selected = null;
            _active = Model.Selected;
        }

        _ids.Clear();
        Index(Model.Root);
        _collapsed.RemoveWhere(key => !_ids.ContainsKey(key));
        if (_selected != Model.Selected)
        {
            // A restored selection, such as browser Back, must be visible even if the user collapsed its ancestors.
            _selected = Model.Selected;
            if (_selected is not null && Ancestors(Model.Root, _selected) is { } ancestors)
            {
                _collapsed.ExceptWith(ancestors);
                _active = _selected;
            }
        }
        if (_active is null || !Visible().Any(row => row.Node.Key == _active))
        {
            _active = Model.Root.Key;
        }

        void Index(AgentTreeNode node)
        {
            _ids.TryAdd(node.Key, _ids.Count);
            foreach (var child in node.Children)
            {
                Index(child);
            }
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        try
        {
            if (firstRender)
            {
                var module = await JS.InvokeAsync<IJSObjectReference>("import", "./_content/TayOs.Panes/agent-tree.js");
                if (_disposed)
                {
                    await module.DisposeAsync();
                    return;
                }
                _module = module;
                await module.InvokeVoidAsync("connect", _tree);
            }

            if (_focusPending && _module is not null)
            {
                _focusPending = false;
                await _module.InvokeVoidAsync("focusActive", _tree);
            }
        }
        catch (JSDisconnectedException)
        {
        }
    }

    private static List<string>? Ancestors(AgentTreeNode node, string key)
    {
        if (node.Key == key)
        {
            return [];
        }
        foreach (var child in node.Children)
        {
            if (Ancestors(child, key) is { } path)
            {
                path.Add(node.Key);
                return path;
            }
        }
        return null;
    }

    private string Id(AgentTreeNode node) => $"{_prefix}-{_ids.GetValueOrDefault(node.Key)}";

    /// <summary>The visible nodes in reading order, which is the order the arrow keys move through.</summary>
    private List<Row> Visible()
    {
        var rows = new List<Row>();
        Add(new(Model.Root, null, 1, 1, 1));
        return rows;

        void Add(Row row)
        {
            rows.Add(row);
            var children = row.Node.Children;
            if (children.Count == 0 || _collapsed.Contains(row.Node.Key))
            {
                return;
            }
            for (var i = 0; i < children.Count; i++)
            {
                Add(new(children[i], row.Node, row.Level + 1, i + 1, children.Count));
            }
        }
    }

    private void Focus(Row row)
    {
        _active = row.Node.Key;
        _focusPending = true;
    }

    private Task Activate(Row row)
    {
        Focus(row);
        if (Model.OnSelect.HasDelegate)
        {
            return Model.OnSelect.InvokeAsync(row.Node.Key);
        }
        SetOpen(row, _collapsed.Contains(row.Node.Key));
        return Task.CompletedTask;
    }

    private Task ActivateChevron(Row row)
    {
        if (row.Node.Children.Count == 0)
        {
            return Activate(row);
        }
        Focus(row);
        SetOpen(row, _collapsed.Contains(row.Node.Key));
        return Task.CompletedTask;
    }

    private void SetOpen(Row row, bool open)
    {
        if (row.Node.Children.Count == 0)
        {
            return;
        }
        if (open)
        {
            _collapsed.Remove(row.Node.Key);
        }
        else
        {
            _collapsed.Add(row.Node.Key);
        }
    }

    private Task KeyDown(Row row, KeyboardEventArgs args)
    {
        if (args.AltKey || args.CtrlKey || args.MetaKey || args.ShiftKey)
        {
            return Task.CompletedTask;
        }

        var rows = Visible();
        var index = rows.FindIndex(candidate => candidate.Node.Key == row.Node.Key);
        if (index < 0)
        {
            return Task.CompletedTask;
        }

        var branch = row.Node.Children.Count > 0;
        var open = branch && !_collapsed.Contains(row.Node.Key);
        switch (args.Key)
        {
            case "ArrowDown" when index + 1 < rows.Count: Focus(rows[index + 1]); break;
            case "ArrowUp" when index > 0: Focus(rows[index - 1]); break;
            case "Home": Focus(rows[0]); break;
            case "End": Focus(rows[^1]); break;
            case "ArrowRight" when branch && !open: SetOpen(row, true); break;
            case "ArrowRight" when open: Focus(rows[index + 1]); break;
            case "ArrowLeft" when open: SetOpen(row, false); break;
            case "ArrowLeft" when row.Parent is { } parent: Focus(rows.First(candidate => candidate.Node == parent)); break;
            case "Enter" or " " when Model.OnSelect.HasDelegate: return Activate(row);
            case "Enter" or " " when branch: SetOpen(row, !open); break;
        }
        return Task.CompletedTask;
    }

    private static string Outline(Row row) => row.Parent is { } parent
        ? $"Subagent level {row.Level - 1}, {row.Position} of {row.SetSize} in {parent.Title}"
        : "Root agent";

    private static string Hidden(AgentTreeNode node)
    {
        var count = Count(node) - 1;
        return count == 1 ? "Collapsed: 1 subagent hidden." : $"Collapsed: {count} subagents hidden.";

        static int Count(AgentTreeNode node) => 1 + node.Children.Sum(Count);
    }

    private static string StatusText(AgentSubagentStatus status) => status switch
    {
        AgentSubagentStatus.UpdateAvailable => "Update available",
        AgentSubagentStatus.NeedsReview => "Needs review",
        _ => "Current",
    };

    private static string StatusId(AgentSubagentStatus status) => status switch
    {
        AgentSubagentStatus.UpdateAvailable => "update-available",
        AgentSubagentStatus.NeedsReview => "needs-review",
        _ => "current",
    };

    private static StatusTone Tone(AgentSubagentStatus status) => status switch
    {
        AgentSubagentStatus.UpdateAvailable => StatusTone.Accent,
        AgentSubagentStatus.NeedsReview => StatusTone.Warning,
        _ => StatusTone.Success,
    };

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        if (disposing && _module is { } module)
        {
            _module = null;
            _ = DisposeModuleAsync(module);
        }
        base.Dispose(disposing);
    }

    private static async Task DisposeModuleAsync(IJSObjectReference module)
    {
        try
        {
            await module.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
        }
    }

    private sealed record Row(AgentTreeNode Node, AgentTreeNode? Parent, int Level, int Position, int SetSize);
}
