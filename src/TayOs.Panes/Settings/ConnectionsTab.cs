using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;

namespace TayOs.Components.Panes.Settings;

/// <summary>
/// Lists every registered connection group with what needs attention first, and shows the selected row, group settings or
/// add flow beside the list, or as a sheet over it on narrow panes. The route holds the selection.
/// </summary>
public sealed class ConnectionsTab : ControlPane
{
    [Inject] private ConnectionGroups Groups { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;
    [Inject] private IEnumerable<ISettingsSection> Sections { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<ConnectionsTab> Logger { get; set; } = default!;

    private readonly Dictionary<string, ConnectionGroupRows> _rows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _versions = new(StringComparer.Ordinal);
    private PaneDestination? _destination;
    private (IConnectionGroup Group, ConnectionSelection Selection)? _selected;
    private string? _missingGroup;

    protected override string DetailBackLabel => "Back to connections";

    protected override EventCallback DetailBack => Navigation is { Navigate.HasDelegate: true } navigation
        ? Bind(ConnectionRoutes.List, navigation.Navigate.InvokeAsync)
        : default;

    protected override PaneDetailPresentation DetailPresentation =>
        _selected is { } selected ? selected.Group.Presentation(selected.Selection) : PaneDetailPresentation.Sheet;

    protected override string DetailLabel => Choosing ? "Add connection"
        : _selected is { } selected ? DetailTitle(selected.Group, selected.Selection) : "Connection";
    private bool Choosing => _destination == ConnectionRoutes.Chooser;

    protected override Task OnInitializedAsync()
    {
        foreach (var group in Groups.InOrder)
            Watch(group.ChangeTopics, () => LoadAsync(group));
        return Task.WhenAll(Groups.InOrder.Select(LoadAsync));
    }

    protected override void OnParametersSet()
    {
        var destination = Navigation?.Current;
        if (destination == _destination)
            return;
        _destination = destination;
        _missingGroup = null;
        _selected = null;
        if (ConnectionRoutes.Read(destination) is { } route)
        {
            var group = Groups.InOrder.FirstOrDefault(group => group.Id == route.GroupId);
            if (group is null || (route.Selection.Kind == ConnectionDetailKind.Add && group.AddAction is null))
                _missingGroup = route.GroupId;
            else if (route.Selection.Kind != ConnectionDetailKind.Group || group.GroupDetail is not null)
                _selected = (group, route.Selection);
        }

        if (Choosing || _selected is not null || _missingGroup is not null)
            ShowDetail();
        else
            CloseDetail();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        var choices = new List<ConnectionAddChoice>();
        foreach (var entry in Groups.InOrder)
            if (entry.AddAction is { } action)
                choices.Add(new(entry.Id, entry.Icon, action.Title, entry.AddDescription, ConnectionRoutes.StartFromChooser(entry.Id)));
        if (choices.Count > 0)
            yield return new PaneButtonControl("add-connection", PaneRegion.CommandActions,
                new("Add connection", default) { Kind = PaneActionKind.Primary, Icon = "+ ", Href = Routes.Href(ConnectionRoutes.Chooser), SameTab = true });

        if (Context.ConnectionAddConfirmation is { } confirmation)
            yield return new PaneStateControl("connection-added", _selected is null ? PaneRegion.Top : PaneRegion.Detail,
                PaneStateKind.Notice, confirmation);

        var groups = Groups.InOrder.Select(group => new ConnectionsListGroup(group.Id, group.Title, group.Icon,
            _rows.GetValueOrDefault(group.Id), _failed.Contains(group.Id),
            group.AddAction is null ? null : Routes.Href(ConnectionRoutes.Add(group.Id)),
            group.AddAction?.Title, group.GroupDetail is { } settings ? Routes.Href(ConnectionRoutes.Group(group.Id)) : null,
            group.GroupDetail?.Title, Handle(() => LoadAsync(group)))
        {
            RowHref = row => Routes.Href(ConnectionRoutes.Item(group.Id, row)),
        }).ToArray();
        var attention = ConnectionGroups.Attention(groups.Where(group => group.Rows is not null)
                .Select(group => (group.Id, group.Rows!)))
            .Select(item => new ConnectionsAttentionItem(item.GroupId, groups.First(group => group.Id == item.GroupId).Title,
                item.Row, Routes.Href(ConnectionRoutes.Item(item.GroupId, item.Row.Id))))
            .ToArray();
        var services = Sections.Any(section => section.Id == SettingsPaneView.ProvidersSection)
            ? Routes.Href(SettingsPaneView.Destination(SettingsPaneView.ProvidersSection)) : null;
        var selected = _selected is { Group: var group, Selection: var selection } ? (group.Id, selection) : ((string, ConnectionSelection)?)null;
        yield return PaneControl.For<ConnectionsList, ConnectionsListData>("connections", PaneRegion.Main,
            new(groups, attention, selected, services));

        if (Choosing)
            yield return PaneControl.For<ConnectionsChooser, IReadOnlyList<ConnectionAddChoice>>("connection-chooser", PaneRegion.Detail, choices);
        else
            foreach (var control in DetailControls())
                yield return control;
    }

    private IEnumerable<PaneControl> DetailControls()
    {
        if (_missingGroup is not null)
        {
            yield return new PaneStateControl("connection-missing", PaneRegion.Detail, PaneStateKind.Notice,
                "This kind of connection isn't available.", new("Back to connections", DetailBack));
            yield break;
        }
        if (_selected is not { Group: var group, Selection: var selection })
            yield break;

        var row = selection.ItemId is { } item ? _rows.GetValueOrDefault(group.Id)?.Rows.FirstOrDefault(row => row.Id == item) : null;
        yield return PaneControl.For<ConnectionDetailHeader, ConnectionDetailHeaderData>("connection-detail-header", PaneRegion.Detail,
            new(group.Title, DetailTitle(group, selection), row?.Subtitle, row?.Attention));
        var controls = selection.Kind switch
        {
            ConnectionDetailKind.Add => group.AddAction?.Controls ?? [],
            ConnectionDetailKind.Group => group.GroupDetail?.Controls ?? [],
            _ => group.RowDetail(selection.ItemId!),
        };
        foreach (var control in controls)
            yield return control.Region == PaneRegion.Detail ? control : control with { Region = PaneRegion.Detail };
    }

    private string DetailTitle(IConnectionGroup group, ConnectionSelection selection) => selection.Kind switch
    {
        ConnectionDetailKind.Add => group.AddAction?.Title ?? group.Title,
        ConnectionDetailKind.Group => group.GroupDetail?.Title ?? group.Title,
        _ => _rows.GetValueOrDefault(group.Id)?.Rows.FirstOrDefault(row => row.Id == selection.ItemId)?.Title ?? group.Title,
    };

    private async Task LoadAsync(IConnectionGroup group)
    {
        if (User is not { } user)
            return;
        var version = _versions[group.Id] = _versions.GetValueOrDefault(group.Id) + 1;
        try
        {
            var rows = await group.ReadAsync(user, Context, Lifetime);
            if (version == _versions[group.Id] && !Lifetime.IsCancellationRequested)
            {
                var listed = _rows.GetValueOrDefault(group.Id);
                _rows[group.Id] = rows;
                _failed.Remove(group.Id);
                // A refresh that drops the open row (it was removed here or elsewhere) closes its detail.
                if (_selected is { Selection: { Kind: ConnectionDetailKind.Row, ItemId: { } item } } selected && selected.Group == group
                    && listed?.Rows.Any(row => row.Id == item) == true && rows.Rows.All(row => row.Id != item)
                    && DetailBack.HasDelegate)
                {
                    await DetailBack.InvokeAsync();
                }
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (Failures.IsTransient(exception) || Failures.IsSavedDataUnavailable(exception))
        {
            Logger.LogWarning("Could not load a connection group ({FailureType}).", exception.GetType().Name);
            if (version == _versions[group.Id] && !Lifetime.IsCancellationRequested)
                _failed.Add(group.Id);
        }
    }
}
