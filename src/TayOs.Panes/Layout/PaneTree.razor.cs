using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace TayOs.Components.Panes.Layout;

public partial class PaneTree : IAsyncDisposable
{
    private const string LoadError = "Could not load children. Collapse and expand to retry.";

    [Parameter, EditorRequired] public string Label { get; set; } = "";
    [Parameter, EditorRequired] public IReadOnlyList<PaneTreeNode> Nodes { get; set; } = [];
    [Parameter] public IReadOnlySet<string> CheckedKeys { get; set; } = new HashSet<string>();
    [Parameter] public EventCallback<PaneTreeCheckChange> OnCheckChanged { get; set; }
    [Parameter] public Func<PaneTreeNode, CancellationToken, Task<IReadOnlyList<PaneTreeNode>>>? LoadChildren { get; set; }
    [Parameter] public RenderFragment<PaneTreeNode>? Icon { get; set; }
    [Inject] private ILogger<PaneTree> Logger { get; set; } = default!;

    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, NodeState> _states = new(StringComparer.Ordinal);
    private readonly List<Row> _rows = [];
    private ElementReference _tree;
    private string _filter = "";
    private string? _active;
    private bool _hasChecks;
    private bool _focusPending;
    private IJSObjectReference? _module;
    private bool _disposed;

    private string? Status => _rows.Any(row => row.Open && State(row.Node).Loading) ? "Loading children..."
        : _rows.Count == 0 ? (_filter.Length == 0 ? "No items." : "No matching items.") : null;

    protected override void OnParametersSet() => Rebuild();

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        try
        {
            if (firstRender)
            {
                var module = await JS.InvokeAsync<IJSObjectReference>("import", "./_content/TayOs.Panes/pane-tree.js");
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
        catch (JSDisconnectedException) { return; }

        // Only request visible, open branches. Re-rendering after a load can reveal another one.
        await Task.WhenAll(_rows.Where(row => row.Open).Select(row => LoadAsync(row.Node)).ToArray());
    }

    private bool IsChecked(PaneTreeNode node) => node.LockedChecked || (node.Checkable && CheckedKeys.Contains(node.Key));
    private static bool HasCheck(PaneTreeNode node) => node.Checkable || node.LockedChecked;
    private static string Aria(bool value) => value ? "true" : "false";

    private NodeState State(PaneTreeNode node)
    {
        if (!_states.TryGetValue(node.Key, out var state))
            _states.Add(node.Key, state = new());
        return state;
    }

    private IReadOnlyList<PaneTreeNode> Children(PaneTreeNode node) => node.Children ?? State(node).Loaded ?? [];

    private void Rebuild()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        _hasChecks = false;
        var roots = Project(Nodes, seen);
        foreach (var removed in _states.Keys.Where(key => !seen.Contains(key)).ToArray())
            _states.Remove(removed);
        _rows.Clear();
        AddRows(roots, parent: null, level: 1);
        if (!_rows.Exists(row => row.Node.Key == _active))
            _active = _rows.FirstOrDefault()?.Node.Key;
    }

    private List<Branch> Project(IReadOnlyList<PaneTreeNode> nodes, HashSet<string> seen)
    {
        var branches = new List<Branch>(nodes.Count);
        foreach (var node in nodes)
        {
            if (!seen.Add(node.Key))
                throw new InvalidOperationException($"PaneTree node keys must be unique: '{node.Key}'.");

            _hasChecks |= HasCheck(node);
            var state = State(node);
            var children = Project(Children(node), seen);
            var checkedBelow = children.Exists(child => child.CheckedBelow || IsChecked(child.Node));
            state.Expanded ??= IsChecked(node) || checkedBelow;
            var matches = _filter.Length == 0 || node.Label.Contains(_filter, StringComparison.OrdinalIgnoreCase);
            branches.Add(new(node, children, checkedBelow, matches || children.Exists(child => child.Matches)));
        }
        return branches;
    }

    private void AddRows(List<Branch> branches, string? parent, int level)
    {
        var visible = branches.Where(branch => branch.Matches).ToArray();
        for (var index = 0; index < visible.Length; index++)
        {
            var branch = visible[index];
            var node = branch.Node;
            var state = State(node);
            var hasVisibleChildren = branch.Children.Exists(child => child.Matches);
            var canLoad = node.HasUnloadedChildren && node.Children is null && state.Loaded is null && LoadChildren is not null;
            var expandable = hasVisibleChildren || canLoad;
            var open = expandable && (_filter.Length == 0
                ? state.Expanded == true
                : state.FilterExpanded ?? hasVisibleChildren);
            _rows.Add(new(node, parent, level, index + 1, visible.Length, expandable, open, branch.CheckedBelow));
            if (open)
                AddRows(branch.Children, node.Key, level + 1);
        }
    }

    private string? Describe(Row row, string? reason)
    {
        var details = new List<string>();
        if (row.Node.Count is { } count)
            details.Add($"Count: {count}.");
        if (row.CheckedBelow)
            details.Add("Contains checked items.");
        if (reason is not null)
            details.Add(reason);
        if (State(row.Node).Failed && row.Open)
            details.Add(LoadError);
        return details.Count == 0 ? null : string.Join(" ", details);
    }

    private void FilterChanged(ChangeEventArgs args)
    {
        _filter = (args.Value as string ?? "").Trim();
        foreach (var state in _states.Values)
            state.FilterExpanded = null;
        Rebuild();
    }

    private async Task LoadAsync(PaneTreeNode node)
    {
        var state = State(node);
        if (_disposed || LoadChildren is not { } load || !node.HasUnloadedChildren
            || node.Children is not null || state.Loaded is not null || state.Loading || state.Failed)
            return;

        state.Loading = true;
        StateHasChanged();
        try
        {
            state.Loaded = await load(node, _lifetime.Token);
        }
        catch (OperationCanceledException) when (_disposed)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not load tree children.");
            state.Failed = true;
        }
        finally
        {
            state.Loading = false;
        }

        if (!_disposed && _states.TryGetValue(node.Key, out var current) && current == state)
        {
            Rebuild();
            StateHasChanged();
        }
    }

    private void SetOpen(Row row, bool open)
    {
        var state = State(row.Node);
        if (_filter.Length == 0)
            state.Expanded = open;
        else
            state.FilterExpanded = open;
        if (!open)
            state.Failed = false;
        Rebuild();
    }

    private void ClickExpand(Row row)
    {
        Focus(row);
        if (row.Branch)
            SetOpen(row, !row.Open);
    }

    private Task ClickCheckAsync(Row row)
    {
        Focus(row);
        return ToggleAsync(row.Node);
    }

    private Task ClickLabelAsync(Row row)
    {
        if (HasCheck(row.Node))
            return ClickCheckAsync(row);
        ClickExpand(row);
        return Task.CompletedTask;
    }

    private async Task ToggleAsync(PaneTreeNode node)
    {
        if (!node.Checkable || node.LockedChecked || node.DisabledReason is not null)
            return;

        await OnCheckChanged.InvokeAsync(new PaneTreeCheckChange(node.Key, !IsChecked(node)));
        if (!_disposed)
            Rebuild();
    }

    private void Focus(Row row)
    {
        _active = row.Node.Key;
        _focusPending = true;
    }

    private Task KeyDownAsync(Row row, KeyboardEventArgs args)
    {
        if (args.AltKey || args.CtrlKey || args.MetaKey || args.ShiftKey)
            return Task.CompletedTask;

        var index = _rows.IndexOf(row);
        if (index < 0)
            return Task.CompletedTask;

        switch (args.Key)
        {
            case "ArrowDown" when index + 1 < _rows.Count: Focus(_rows[index + 1]); break;
            case "ArrowUp" when index > 0: Focus(_rows[index - 1]); break;
            case "Home": Focus(_rows[0]); break;
            case "End": Focus(_rows[^1]); break;
            case "ArrowRight" when row.Branch && !row.Open: SetOpen(row, true); break;
            case "ArrowRight" when index + 1 < _rows.Count && _rows[index + 1].Parent == row.Node.Key:
                Focus(_rows[index + 1]);
                break;
            case "ArrowLeft" when row.Open: SetOpen(row, false); break;
            case "ArrowLeft" when _rows.Find(candidate => candidate.Node.Key == row.Parent) is { } parent:
                Focus(parent);
                break;
            case " " when !args.Repeat: return ToggleAsync(row.Node);
        }
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        if (_module is not null)
        {
            try { await _module.DisposeAsync(); }
            catch (JSDisconnectedException) { }
        }
    }

    private sealed class NodeState
    {
        public bool? Expanded { get; set; }
        public bool? FilterExpanded { get; set; }
        public IReadOnlyList<PaneTreeNode>? Loaded { get; set; }
        public bool Loading { get; set; }
        public bool Failed { get; set; }
    }

    private sealed record Branch(PaneTreeNode Node, List<Branch> Children, bool CheckedBelow, bool Matches);

    private sealed record Row(PaneTreeNode Node, string? Parent, int Level, int Position, int SetSize,
        bool Branch, bool Open, bool CheckedBelow);
}
