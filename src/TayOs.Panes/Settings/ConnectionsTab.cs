using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Services;

namespace TayOs.Components.Panes.Settings;

/// <summary>
/// Lists every registered connection group with what needs attention first, and shows the selected row, group settings or
/// add flow beside the list, or as a sheet over it on narrow panes. The route holds the selection.
/// </summary>
public sealed class ConnectionsTab : ControlPane
{
    [Inject] private ConnectionGroups Groups { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;
    [Inject] private IEnumerable<IHostEnvironment> Environments { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<ConnectionsTab> Logger { get; set; } = default!;

    private readonly Dictionary<string, ConnectionGroupRows> _rows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _versions = new(StringComparer.Ordinal);
    private PaneDestination? _destination;
    private (IConnectionGroup Group, ConnectionSelection Selection)? _selected;
    private string? _missingGroup;
    private IReadOnlyList<IConnectionGroup> _groups = [];
    private ILookup<string, IntegrationProviderChoice> _services = Array.Empty<IntegrationProviderChoice>().ToLookup(choice => "");
    private Dictionary<string, ConnectionAttention> _serviceAttention = new(StringComparer.Ordinal);
    private bool _servicesFailed;
    private bool _serviceAttentionFailed;
    private bool _servicesLoaded;
    private int _serviceVersion;

    protected override string DetailBackLabel => "Back to connections";

    protected override EventCallback DetailBack => Navigation is { Navigate.HasDelegate: true } navigation
        ? Bind(ConnectionRoutes.List, navigation.Navigate.InvokeAsync)
        : default;

    protected override PaneDetailPresentation DetailPresentation =>
        _selected is { } selected && selected.Selection.Kind != ConnectionDetailKind.Service
            ? selected.Group.Presentation(selected.Selection) : PaneDetailPresentation.Sheet;

    protected override string DetailLabel => Choosing ? "Add connection"
        : _selected is { } selected ? DetailTitle(selected.Group, selected.Selection) : "Connection";
    private bool Choosing => _destination == ConnectionRoutes.Chooser;

    protected override Task OnInitializedAsync()
    {
        _groups = Environments.Any(environment => environment.IsDevelopment())
            ? [.. Groups.InOrder, new OtherServices(), new DevelopmentSamples()]
            : [.. Groups.InOrder, new OtherServices()];
        foreach (var group in _groups)
            Watch(group.ChangeTopics, () => LoadAsync(group));
        Watch([IUserProviders.Changed, .. _groups.SelectMany(group => group.ServiceAttentionTopics).Distinct()], LoadServicesAsync);
        return Task.WhenAll(_groups.Select(LoadAsync).Append(LoadServicesAsync()));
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
            var group = _groups.FirstOrDefault(group => group.Id == route.GroupId);
            if (group is null)
                _missingGroup = route.GroupId;
            else if ((route.Selection.Kind != ConnectionDetailKind.Group || group.GroupDetail is not null)
                && (route.Selection.Kind != ConnectionDetailKind.Add || group.AddAction is not null))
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
        foreach (var entry in _groups)
            if (entry.AddAction is { } action)
                choices.Add(new(entry.Id, entry.Icon, action.Title, entry.AddDescription, ConnectionRoutes.StartFromChooser(entry.Id)));
        if (choices.Count > 0)
            yield return new PaneButtonControl("add-connection", PaneRegion.CommandActions,
                new("Add connection", default) { Kind = PaneActionKind.Primary, Icon = "+ ", Href = Routes.Href(ConnectionRoutes.Chooser), SameTab = true });

        if (Context.ConnectionAddConfirmation is { } confirmation)
            yield return new PaneStateControl("connection-added", _selected is null ? PaneRegion.Top : PaneRegion.Detail,
                PaneStateKind.Notice, confirmation);

        var groups = _groups.Where(group => group is not ServiceConnectionGroup || _services[group.Id].Any())
            .Select(group => new ConnectionsListGroup(group.Id, group.Title, group.Icon,
            _rows.GetValueOrDefault(group.Id), _failed.Contains(group.Id),
            group.AddAction is not null ? Routes.Href(ConnectionRoutes.Add(group.Id)) : null,
            group.AddAction?.Title, group.GroupDetail is { } settings ? Routes.Href(ConnectionRoutes.Group(group.Id)) : null,
            group.GroupDetail?.Title, Handle(() => LoadAsync(group)))
        {
            RowHref = row => Routes.Href(ConnectionRoutes.Item(group.Id, row)),
            Services = [.. _services[group.Id].Select(choice => new ConnectionsServiceItem(
                ServiceRow(group, choice), Routes.Href(ConnectionRoutes.Service(group.Id, choice.Provider.Id))))],
        }).ToArray();
        var attention = ConnectionGroups.Attention(groups.Where(group => group.Rows is not null)
                .Select(group => (group.Id, group.Rows!)))
            .Select(item => new ConnectionsAttentionItem(item.GroupId, groups.First(group => group.Id == item.GroupId).Title,
                item.Row, Routes.Href(ConnectionRoutes.Item(item.GroupId, item.Row.Id)), ConnectionDetailKind.Row))
            .Concat(groups.SelectMany(group => group.Services.Where(item => item.Row.Attention is not null)
                .Select(item => new ConnectionsAttentionItem(group.Id, group.Title, item.Row, item.Href, ConnectionDetailKind.Service))))
            .ToArray();
        var selected = _selected is { Group: var group, Selection: var selection } ? (group.Id, selection) : ((string, ConnectionSelection)?)null;
        yield return PaneControl.For<ConnectionsList, ConnectionsListData>("connections", PaneRegion.Main,
            new(groups, attention, selected));
        if (_servicesFailed)
            yield return new PaneStateControl("services-unavailable", PaneRegion.Main, PaneStateKind.Error,
                "Service settings are temporarily unavailable.", new("Try again", Handle(LoadServicesAsync)));
        if (_serviceAttentionFailed)
            yield return new PaneStateControl("service-attention-unavailable", PaneRegion.Main, PaneStateKind.Error,
                "Some services couldn't be checked for issues.", new("Try again", Handle(LoadServicesAsync)));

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

        var service = selection.Kind == ConnectionDetailKind.Service ? FindService(group, selection) : null;
        var row = service is not null ? ServiceRow(group, service) : selection.Kind == ConnectionDetailKind.Row
            ? _rows.GetValueOrDefault(group.Id)?.Rows.FirstOrDefault(row => row.Id == selection.ItemId) : null;
        yield return PaneControl.For<ConnectionDetailHeader, ConnectionDetailHeaderData>("connection-detail-header", PaneRegion.Detail,
            new(group.Title, DetailTitle(group, selection), service is null ? row?.Subtitle : null, row?.Attention));
        var controls = selection.Kind switch
        {
            ConnectionDetailKind.Add => group.AddAction?.Controls ?? [],
            ConnectionDetailKind.Group => group.GroupDetail?.Controls ?? [],
            ConnectionDetailKind.Service when service is not null =>
                [new OwnedConnectionControl<ServiceSettings>($"service-{group.Id}-{service.Provider.Id}", selection)],
            ConnectionDetailKind.Service when _servicesFailed =>
                [new PaneStateControl("service-unavailable", PaneRegion.Detail, PaneStateKind.Error,
                    "Service settings are temporarily unavailable.", new("Try again", Handle(LoadServicesAsync)))],
            ConnectionDetailKind.Service when _servicesLoaded =>
                [new PaneStateControl("service-missing", PaneRegion.Detail, PaneStateKind.Notice, "This service isn't available here.")],
            ConnectionDetailKind.Service =>
                [new PaneStateControl("service-loading", PaneRegion.Detail, PaneStateKind.Loading, "Loading service settings…")],
            _ => group.RowDetail(selection.ItemId!),
        };
        foreach (var control in controls)
            yield return control.Region == PaneRegion.Detail ? control : control with { Region = PaneRegion.Detail };
    }

    private string DetailTitle(IConnectionGroup group, ConnectionSelection selection) => selection.Kind switch
    {
        ConnectionDetailKind.Add => group.AddAction?.Title ?? group.Title,
        ConnectionDetailKind.Group => group.GroupDetail?.Title ?? group.Title,
        ConnectionDetailKind.Service => FindService(group, selection)?.Provider.DisplayName ?? group.Title,
        _ => _rows.GetValueOrDefault(group.Id)?.Rows.FirstOrDefault(row => row.Id == selection.ItemId)?.Title ?? group.Title,
    };

    private IntegrationProviderChoice? FindService(IConnectionGroup group, ConnectionSelection selection) =>
        _services[group.Id].FirstOrDefault(choice => choice.Provider.Id == selection.ItemId);

    private ConnectionRow ServiceRow(IConnectionGroup group, IntegrationProviderChoice choice) =>
        new(choice.Provider.Id, choice.Provider.DisplayName,
            !choice.Configured ? "Not configured on this server" : choice.Provider.RequiresSetup
                ? choice.Enabled ? "On" : "Off" : choice.Provider.Description,
            !choice.Enabled && User is { } user
                ? _serviceAttention.GetValueOrDefault(choice.Provider.Id) ?? group.ServiceAttention(user, choice) : null);

    private async Task LoadServicesAsync()
    {
        if (User is not { } user || user.Features.Get<IUserProviders>() is not { } providers)
        {
            _servicesLoaded = true;
            return;
        }
        var version = ++_serviceVersion;
        try
        {
            var choices = await providers.ListAsync(Lifetime);
            if (version != _serviceVersion || Lifetime.IsCancellationRequested)
                return;
            var samples = _groups.OfType<DevelopmentSamples>().SingleOrDefault();
            var services = choices.Where(choice => !choice.Provider.DevelopmentOnly || samples is not null)
                .ToLookup(choice => choice.Provider.DevelopmentOnly ? samples!.Id
                    : Groups.InOrder.FirstOrDefault(group => group.ClaimsService(choice.Provider))?.Id ?? OtherServices.GroupId,
                    StringComparer.Ordinal);
            var attention = new Dictionary<string, ConnectionAttention>(StringComparer.Ordinal);
            var attentionFailed = false;
            foreach (var group in _groups)
                foreach (var choice in services[group.Id].Where(choice => !choice.Enabled))
                {
                    try
                    {
                        if (await group.ReadServiceAttentionAsync(user, choice, Lifetime) is { } reason)
                            attention.Add(choice.Provider.Id, reason);
                    }
                    catch (Exception exception) when (Failures.IsTransient(exception) || Failures.IsSavedDataUnavailable(exception))
                    {
                        Logger.LogWarning("Could not check connection service attention ({FailureType}).", exception.GetType().Name);
                        attentionFailed = true;
                    }
                }
            if (version != _serviceVersion || Lifetime.IsCancellationRequested)
                return;
            _services = services;
            _serviceAttention = attention;
            _serviceAttentionFailed = attentionFailed;
            _servicesFailed = false;
            _servicesLoaded = true;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (Failures.IsTransient(exception) || Failures.IsSavedDataUnavailable(exception))
        {
            Logger.LogWarning("Could not load connection services ({FailureType}).", exception.GetType().Name);
            if (version == _serviceVersion && !Lifetime.IsCancellationRequested)
                _servicesFailed = true;
        }
    }

    private sealed class OtherServices : ServiceConnectionGroup
    {
        internal const string GroupId = "other-services";
        public override string Id => GroupId;
        public override string Title => "Other services";
        public override string Icon => "◈";
        public override bool ClaimsService(IntegrationProvider provider) => false;
    }

    private sealed class DevelopmentSamples : ServiceConnectionGroup
    {
        public override string Id => "development-samples";
        public override string Title => "Development samples";
        public override string Icon => "◈";
        public override bool ClaimsService(IntegrationProvider provider) => false;
    }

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
