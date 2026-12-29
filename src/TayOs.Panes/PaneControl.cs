using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes.Layout;

namespace TayOs.Components.Panes;

public enum PaneRegion
{
    CommandInfo,
    CommandActions,
    Rail,
    Intro,
    Top,
    Primary,
    Main,
    Side,
    Detail,
}

public enum PaneArrangement
{
    Stacked,
    Overview,
}

/// <summary>How a narrow (stacked) pane shows a selected item's detail. Wide panes always keep list and detail side by side.</summary>
public enum PaneDetailPresentation
{
    /// <summary>The detail replaces the list, with a button back to it.</summary>
    Replace,

    /// <summary>The detail rises as a bottom sheet over the list, which stays in place behind it.</summary>
    Sheet,

    /// <summary>Like <see cref="Sheet"/>, but the sheet fills the pane's height for long tasks such as forms.</summary>
    TallSheet,
}

/// <summary>An application-authored control. IDs are unique within the pane and stable across refreshes.</summary>
public abstract record PaneControl(string Id, PaneRegion Region)
{
    public int Order { get; init; }
    public bool Visible { get; init; } = true;

    public static PaneControl For<TComponent>(string id, PaneRegion region) where TComponent : PaneControlComponent =>
        new CustomControl(id, region, typeof(TComponent), null);

    public static PaneControl For<TComponent, TModel>(string id, PaneRegion region, TModel model)
        where TComponent : PaneControlComponent<TModel>
        where TModel : notnull => new CustomControl(id, region, typeof(TComponent), model);

    internal interface ComponentControl
    {
        Type Type { get; }
        object? Model { get; }
        IEnumerable<KeyValuePair<string, object?>> Parameters => [];
    }

    private sealed record CustomControl(string Id, PaneRegion Region, Type Type, object? Model)
        : PaneControl(Id, Region), ComponentControl;
}

public abstract class PaneControlComponent : PaneComponent
{
    /// <summary>The page block this control renders in, when a page layout places it.</summary>
    [CascadingParameter] public PageBlockPresence? BlockPresence { get; set; }

    /// <summary>
    /// Whether the control currently renders nothing, such as a card with no source to show. A page block whose controls
    /// all render nothing counts as unavailable.
    /// </summary>
    protected virtual bool RendersNothing => false;

    protected override void OnAfterRender(bool firstRender) => BlockPresence?.Report(this, !RendersNothing);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            BlockPresence?.Withdraw(this);
        base.Dispose(disposing);
    }
}

/// <summary>
/// Tracks whether a placed page block renders anything. Its control components report after each render. The block is
/// absent only once every reporting component renders nothing; until a component reports, it counts as present.
/// </summary>
public sealed class PageBlockPresence(Action changed)
{
    private readonly Dictionary<object, bool> _reports = new(ReferenceEqualityComparer.Instance);

    public bool IsAbsent => _reports.Count > 0 && !_reports.ContainsValue(true);

    internal void Report(object reporter, bool rendersContent)
    {
        var before = IsAbsent;
        _reports[reporter] = rendersContent;
        if (IsAbsent != before)
            changed();
    }

    internal void Withdraw(object reporter)
    {
        var before = IsAbsent;
        if (_reports.Remove(reporter) && IsAbsent != before)
            changed();
    }
}

public abstract class PaneControlComponent<TModel> : PaneControlComponent
{
    [Parameter, EditorRequired] public TModel Model { get; set; } = default!;
}

public sealed record PaneTextControl(string Id, PaneRegion Region, string Text, string? Class = null, bool Announce = false)
    : PaneControl(Id, Region);

public sealed record PaneStateControl(string Id, PaneRegion Region, PaneStateKind Kind, string Text, PaneButton? Action = null)
    : PaneControl(Id, Region);

public enum PaneActionKind { Secondary, Primary, Refresh, Destructive }

/// <summary>A button, or a link styled as one when <see cref="Href"/> is set.</summary>
public sealed record PaneButton(string Text, EventCallback Click)
{
    public string? Href { get; init; }
    public bool SameTab { get; init; }
    public PaneActionKind Kind { get; init; }
    public bool Busy { get; init; }
    public string? AccessibleLabel { get; init; }
    public string? Class { get; init; }
    public string? Icon { get; init; }
    public string? Controls { get; init; }
    public bool? Expanded { get; init; }
    public bool? Warning { get; init; }
    public bool Pill { get; init; }
    public bool Accent { get; init; }
    public bool Disabled { get; init; }
}

public sealed record PaneButtonControl(string Id, PaneRegion Region, PaneButton Button) : PaneControl(Id, Region);

public sealed record PaneStatus(string Text, StatusTone Tone);

public sealed record PaneListRow(object Key, string Title, string? Text = null, string? Source = null,
    PaneStatus? Status = null, IReadOnlyList<PaneButton>? Actions = null);

public sealed record PaneListControl(string Id, PaneRegion Region, string Title, string HeadingId, IReadOnlyList<PaneListRow> Rows)
    : PaneControl(Id, Region)
{
    public bool CompactCard { get; init; }
    public IReadOnlyList<PaneButton> HeaderActions { get; init; } = [];
}
