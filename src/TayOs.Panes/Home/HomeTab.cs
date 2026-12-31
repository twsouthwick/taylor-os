using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Home;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Home;

/// <summary>Shows the owner's chosen entities by room with their latest state. It reads only; there are no control actions.</summary>
public sealed class HomeTab : ControlPane
{
    private IHomePaneInputs Inputs => RequireUserFeature<IHomePaneInputs>();
    private IAgentOrchestratorService Orchestrator => RequireUserFeature<IAgentOrchestratorService>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private ILogger<HomeTab> Logger { get; set; } = default!;

    private readonly HashSet<string> _queuing = new(StringComparer.Ordinal);
    private readonly HashSet<string> _queueFailures = new(StringComparer.Ordinal);
    private HomePaneData? _data;
    private bool _loadFailed;
    private int _loadVersion;

    protected override async Task OnInitializedAsync()
    {
        Watch([HomeChangeTopics.Entities(), ChangeTopic.Account(), IUserProviders.Changed], LoadAsync);
        await LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (_loadFailed)
        {
            yield return new PaneStateControl("home-load-failed", PaneRegion.Main, PaneStateKind.Error,
                "Saved Home data is temporarily unavailable.", new("Try again", Handle(LoadAsync)));
            yield break;
        }
        if (_data is not { } data)
        {
            yield return new PaneStateControl("home-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading home devices…");
            yield break;
        }

        foreach (var gap in data.MissingAccess)
            yield return new PaneStateControl($"home-access-{gap.Alias}", PaneRegion.Top, PaneStateKind.Notice,
                $"{gap.DisplayName} doesn't have Home access.", AccountSetupLinks.Action(HomePaneView.PaneId));
        if (data.Accounts.Count == 0)
        {
            if (data.MissingAccess.Count == 0)
                yield return new PaneStateControl("home-no-accounts", PaneRegion.Main, PaneStateKind.Empty,
                    "No accounts with Home access are connected.", AccountSetupLinks.Action(HomePaneView.PaneId));
            yield break;
        }

        yield return new PaneButtonControl("home-choose", PaneRegion.CommandActions, ChooseDevices());
        if (data.Accounts.All(account => account.Entities.Count == 0))
        {
            yield return new PaneStateControl("home-no-devices", PaneRegion.Main, PaneStateKind.Empty,
                "Choose the devices you want to see here.", ChooseDevices());
            yield break;
        }

        var labelAccounts = data.Accounts.Count(account => account.Entities.Count > 0) > 1;
        foreach (var account in data.Accounts.Where(account => account.Entities.Count > 0))
        {
            yield return DescribeStatus(account);
            var rooms = account.Entities.GroupBy(entity => entity.Room ?? HomeLimits.OtherRoom, StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(room => string.Equals(room.Key, HomeLimits.OtherRoom, StringComparison.CurrentCultureIgnoreCase)).ThenBy(room => room.Key, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            for (var index = 0; index < rooms.Length; index++)
            {
                var room = rooms[index];
                var id = $"home-room-{account.Alias}-{index}";
                yield return new PaneListControl(id, PaneRegion.Main,
                    labelAccounts ? $"{room.Key} · {account.DisplayName}" : room.Key, $"{id}-title",
                    [.. room.OrderBy(entity => entity.Name, StringComparer.CurrentCultureIgnoreCase).Select(Row)]);
            }
        }
    }

    private PaneListRow Row(HomeEntity entity)
    {
        var now = Clock.GetUtcNow();
        var state = entity.State;
        var text = state switch
        {
            null => "Not read yet",
            { Kind: HomeReadingKind.Home } => "Home",
            { Kind: HomeReadingKind.Away } => "Away",
            { Kind: HomeReadingKind.Value, Value: { } value } => (state.Unit is { } unit ? $"{value} {unit}" : value)
                + (state.LastChanged is { } changed ? $" · changed {SourceRefresh.Age(now - changed)}" : ""),
            _ => "Unavailable"
        };
        PaneStatus? status = state switch
        {
            { Status: HomeSourceStatus.Reconnect } => new("Token rejected", StatusTone.Warning),
            { Status: HomeSourceStatus.Unavailable } => new("Stale", StatusTone.Warning),
            not null when now - state.ReadAt > HomeLimits.StaleAfter => new("Stale", StatusTone.Warning),
            { Kind: HomeReadingKind.Unavailable } => new("Unavailable", StatusTone.Danger),
            _ => null
        };
        return new(entity.EntityId, entity.Name, text, entity.IsSensitive ? "Private" : null, status);
    }

    private PaneStateControl DescribeStatus(HomeAccountEntities account)
    {
        var alias = account.Alias;
        var latest = SourceRefresh.LatestSync(Context.WorkItems, HomeJobKinds.Refresh, alias);
        var refreshing = _queuing.Contains(alias) || latest is { IsTerminal: false };
        var states = account.Entities.Select(entity => entity.State).OfType<HomeEntityState>().ToArray();
        var reconnect = states.Any(state => state.Status == HomeSourceStatus.Reconnect) || latest?.Status == WorkItemStatus.Reconnect;
        var failed = states.Any(state => state.Status == HomeSourceStatus.Unavailable) || latest?.Status == WorkItemStatus.Failed;
        var (kind, text) = refreshing ? (PaneStateKind.Loading, "Refreshing home devices…")
            : reconnect ? (PaneStateKind.Error, "Home Assistant rejected the saved access token. Update it in Accounts.")
            : failed ? (PaneStateKind.Error, "Home Assistant couldn't be reached. Showing the last readings.")
            : states.Length == 0 ? (PaneStateKind.Notice, "Not refreshed yet.")
            : (PaneStateKind.Notice, $"Updated {SourceRefresh.Age(Clock.GetUtcNow() - states.Max(state => state.ReadAt))}.");
        if (_queueFailures.Contains(alias))
            (kind, text) = (PaneStateKind.Error, $"{text} The refresh couldn't be queued.");
        var action = reconnect && !refreshing
            ? new PaneButton("Update in Accounts", default) { Href = Routes.Href(AccountSetupLinks.Account(alias)), SameTab = true }
            : new PaneButton("Refresh", Bind(account, RefreshAsync))
            {
                Kind = PaneActionKind.Refresh, Busy = refreshing, Disabled = refreshing,
                AccessibleLabel = $"Refresh home devices for {account.DisplayName}"
            };
        return new($"home-status-{alias}", PaneRegion.Top, kind, $"{account.DisplayName}: {text}", action);
    }

    private PaneButton ChooseDevices() =>
        new("Choose devices", default) { Href = Routes.Href(new PaneDestination(HomeDevicesPaneView.PaneId)), SameTab = true };

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var data = await Inputs.ReadAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;
            _loadFailed = false;
            _data = data;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot load saved Home data ({FailureType}).", ex.GetType().Name);
            if (version == _loadVersion)
            {
                _loadFailed = true;
                _data = null;
            }
        }
    }

    private async Task RefreshAsync(HomeAccountEntities account)
    {
        var alias = account.Alias;
        if (SourceRefresh.LatestSync(Context.WorkItems, HomeJobKinds.Refresh, alias) is { IsTerminal: false } || !_queuing.Add(alias))
            return;
        _queueFailures.Remove(alias);
        try
        {
            await Orchestrator.QueueAsync(new(Guid.NewGuid().ToString("N"), "Home", $"Refresh home devices: {account.DisplayName}",
                Kind: HomeJobKinds.Refresh, ConnectionAlias: alias), Lifetime);
            if (!Lifetime.IsCancellationRequested)
                await Context.JobsChanged.InvokeAsync();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException || Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot queue a Home refresh ({FailureType}).", ex.GetType().Name);
            _queueFailures.Add(alias);
        }
        finally
        {
            _queuing.Remove(alias);
        }
    }
}
