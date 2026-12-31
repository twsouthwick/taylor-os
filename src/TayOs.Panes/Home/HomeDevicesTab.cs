using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Home;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Home;

/// <summary>
/// Searches the owner's server and manages the allowlist of entities the Home pane shows. A presence or camera entity needs
/// a second confirmation before it's added.
/// </summary>
public sealed class HomeDevicesTab : ControlPane
{
    private IHomePaneInputs Inputs => RequireUserFeature<IHomePaneInputs>();
    private IAgentOrchestratorService Orchestrator => RequireUserFeature<IAgentOrchestratorService>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;
    [Inject] private ILogger<HomeDevicesTab> Logger { get; set; } = default!;

    private HomePaneData? _data;
    // Results belong to the account they were searched on; they're dropped when another account is selected.
    private (string Alias, IReadOnlyList<HomeEntityMatch> Matches)? _results;
    private (string Alias, HomeEntityInfo Entity)? _confirm;
    private (string Alias, HomeEntity Entity)? _editing;
    private string? _alias, _error, _notice, _searchError;
    private string _query = "", _room = "";
    private bool _loadFailed, _searching, _writing;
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
            yield return new PaneStateControl("home-devices-load-failed", PaneRegion.Main, PaneStateKind.Error,
                "Saved Home devices are temporarily unavailable.", new("Try again", Handle(LoadAsync)));
            yield break;
        }
        if (_data is not { } data)
        {
            yield return new PaneStateControl("home-devices-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading home devices…");
            yield break;
        }
        if (data.Accounts.Count == 0)
        {
            yield return new PaneStateControl("home-devices-no-accounts", PaneRegion.Main, PaneStateKind.Empty,
                "No accounts with Home access are connected.", AccountSetupLinks.Action(HomeDevicesPaneView.PaneId));
            yield break;
        }

        yield return new PaneButtonControl("home-devices-open", PaneRegion.CommandActions,
            new("Open Home", default) { Href = Routes.Href(new PaneDestination(HomePaneView.PaneId)), SameTab = true });
        if (_error is { } error)
            yield return new PaneStateControl("home-devices-error", PaneRegion.Top, PaneStateKind.Error, error);
        if (_notice is { } notice)
            yield return new PaneStateControl("home-devices-notice", PaneRegion.Top, PaneStateKind.Notice, notice);

        if (_confirm is { } confirm)
            yield return new PaneListControl("home-devices-confirm", PaneRegion.Main, "Confirm a private device",
                "home-devices-confirm-title",
                [new(confirm.Entity.EntityId, confirm.Entity.Name, PrivacyText(confirm.Entity.Sensitivity),
                    Status: new("Private", StatusTone.Warning), Actions:
                    [
                        new("Add private device", Handle(() => AddAsync(confirm.Alias, confirm.Entity, confirmed: true)))
                        {
                            Kind = PaneActionKind.Primary, Disabled = _writing,
                            AccessibleLabel = $"Add private device {confirm.Entity.Name}"
                        },
                        new("Cancel", Handle(CancelConfirmAsync)) { Disabled = _writing }
                    ])]);

        yield return PaneControl.For<HomeEntitySearch, HomeSearchControl>("home-devices-search", PaneRegion.Main,
            new([.. data.Accounts.Select(account => new HomeAccountChoice(account.Alias, account.DisplayName))], SearchAlias(data), _query,
                _searching || _writing,
                Handle<string>(alias => { _alias = alias; _results = null; _confirm = null; _searchError = null; return Task.CompletedTask; }),
                Handle<string>(query => { _query = query; return Task.CompletedTask; }),
                Handle(SearchAsync)));
        if (_searching)
            yield return new PaneStateControl("home-devices-searching", PaneRegion.Main, PaneStateKind.Loading, "Searching devices…");
        else if (_searchError is { } searchError)
            yield return new PaneStateControl("home-devices-search-error", PaneRegion.Main, PaneStateKind.Error, searchError);
        else if (_results is { Matches.Count: 0 })
            yield return new PaneStateControl("home-devices-no-results", PaneRegion.Main, PaneStateKind.Empty,
                "No devices match. Try part of a name or entity ID.");
        else if (_results is (var alias, var matches) && alias == SearchAlias(data))
            yield return new PaneListControl("home-devices-results", PaneRegion.Main, "Search results", "home-devices-results-title",
                [.. matches.Select(match => ResultRow(alias, match))]);

        if (_editing is { } editing)
            yield return PaneControl.For<HomeRoomEditor, HomeRoomControl>("home-devices-room", PaneRegion.Main,
                new(editing.Entity.Name, _room, _writing,
                    Handle<string>(room => { _room = room; return Task.CompletedTask; }),
                    Handle(SaveRoomAsync), Handle(CancelRoomAsync), editing.Entity.Area));

        var labelAccounts = data.Accounts.Count > 1;
        foreach (var account in data.Accounts)
        {
            var title = $"Chosen devices ({account.Entities.Count} of {HomeLimits.MaxEntitiesPerAccount})";
            yield return new PaneListControl($"home-devices-chosen-{account.Alias}", PaneRegion.Main,
                labelAccounts ? $"{title} · {account.DisplayName}" : title, $"home-devices-chosen-{account.Alias}-title",
                [.. account.Entities.OrderBy(entity => entity.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(entity => ChosenRow(account.Alias, entity))]);
        }
    }

    private PaneListRow ResultRow(string alias, HomeEntityMatch match)
    {
        var entity = match.Entity;
        PaneButton action = match.Added
            ? new("Added", default) { Disabled = true, AccessibleLabel = $"{entity.Name} is already added" }
            : new("Add", Handle(() => AddAsync(alias, entity, confirmed: false)))
            {
                Disabled = _writing, AccessibleLabel = $"Add {entity.Name}"
            };
        return new(entity.EntityId, entity.Name, entity.EntityId,
            Status: entity.IsSensitive ? new("Private", StatusTone.Warning) : null, Actions: [action]);
    }

    private PaneListRow ChosenRow(string alias, HomeEntity entity) => new(entity.EntityId, entity.Name,
        $"{entity.EntityId} · {RoomText(entity)}",
        Status: entity.IsSensitive ? new("Private", StatusTone.Neutral) : null, Actions:
        [
            new("Set room", Handle(() => EditRoomAsync(alias, entity))) { Disabled = _writing, AccessibleLabel = $"Set room for {entity.Name}" },
            new("Remove", Handle(() => RemoveAsync(alias, entity)))
            {
                Kind = PaneActionKind.Destructive, Disabled = _writing, AccessibleLabel = $"Remove {entity.Name}"
            }
        ]);

    private static string RoomText(HomeEntity entity) =>
        entity.Room is { } room ? $"{room} (your label)"
        : entity.Area is { } area ? $"{area} (from Home Assistant)"
        : HomeLimits.OtherRoom;

    private static string PrivacyText(HomeEntitySensitivity sensitivity) => sensitivity == HomeEntitySensitivity.Camera
        ? "This is a camera. Home shows only its state, never images, and never sends it to agents or the model."
        : "This device shows where people are. Home shows only Home or Away, and never sends it to agents or the model.";

    private string? SearchAlias(HomePaneData data) =>
        data.Accounts.FirstOrDefault(account => account.Alias == _alias)?.Alias ?? data.Accounts.FirstOrDefault()?.Alias;

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var data = await Inputs.ReadAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;
            _loadFailed = false;
            _data = data;
            if (_results is (var alias, var matches))
            {
                if (alias != SearchAlias(data) || data.Accounts.FirstOrDefault(account => account.Alias == alias) is not { } account)
                    _results = null;
                else
                {
                    var added = account.Entities.Select(entity => entity.EntityId).ToHashSet(StringComparer.Ordinal);
                    _results = (alias, [.. matches.Select(match => match with { Added = added.Contains(match.Entity.EntityId) })]);
                }
            }
            if (_confirm is { } confirm && confirm.Alias != SearchAlias(data))
                _confirm = null;
            if (_editing is { } editing && data.Accounts.FirstOrDefault(account => account.Alias == editing.Alias)?
                    .Entities.Any(entity => entity.EntityId == editing.Entity.EntityId) != true)
                _editing = null;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot load saved Home devices ({FailureType}).", ex.GetType().Name);
            if (version == _loadVersion)
            {
                _loadFailed = true;
                _data = null;
            }
        }
    }

    private async Task SearchAsync()
    {
        if (_searching || _writing || _data is not { } data || SearchAlias(data) is not { } alias) return;
        var query = _query.Trim();
        _results = null;
        _searchError = _notice = _error = null;
        if (query.Length is < HomeLimits.MinQueryLength or > HomeLimits.MaxQueryLength)
        {
            _searchError = $"Enter {HomeLimits.MinQueryLength}–{HomeLimits.MaxQueryLength} characters of a name or entity ID.";
            return;
        }

        _searching = true;
        try
        {
            var results = await Inputs.SearchAsync(alias, query, Lifetime);
            // A late result is dropped if another account was selected, or the searched one went away, meanwhile.
            if (!Lifetime.IsCancellationRequested && _data is { } current && SearchAlias(current) == alias)
                _results = (alias, results);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (HomeUnavailableException ex)
        {
            _searchError = Unavailable(ex);
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot search Home devices ({FailureType}).", ex.GetType().Name);
            _searchError = "Couldn't search devices. Try again.";
        }
        finally
        {
            _searching = false;
        }
    }

    private Task AddAsync(string alias, HomeEntityInfo entity, bool confirmed)
    {
        if (entity.IsSensitive && !confirmed)
        {
            _confirm = (alias, entity);
            _notice = _error = null;
            return Task.CompletedTask;
        }
        return WriteAsync(async () =>
        {
            var result = await Inputs.AddAsync(alias, entity.EntityId, confirmed, Lifetime);
            if (result != HomeAddResult.NeedsConfirmation)
                _confirm = null;
            switch (result)
            {
                case HomeAddResult.Added:
                    _notice = $"Added {entity.Name}.";
                    await QueueRefreshAsync(alias, entity.Name);
                    break;
                case HomeAddResult.NeedsConfirmation:
                    _confirm = (alias, entity with { Sensitivity = entity.IsSensitive ? entity.Sensitivity : HomeEntitySensitivity.Presence });
                    break;
                case HomeAddResult.AlreadyAdded:
                    _notice = $"{entity.Name} is already added.";
                    break;
                case HomeAddResult.LimitReached:
                    _error = $"You've chosen {HomeLimits.MaxEntitiesPerAccount} devices on this account. Remove one before adding another.";
                    break;
                case HomeAddResult.NotFound:
                    _error = "Home Assistant no longer has that device.";
                    break;
                case HomeAddResult.ConnectionChanged:
                    _results = null;
                    _error = "This account was reconnected. Search again to add the device.";
                    break;
                default:
                    _error = "This account no longer has Home access.";
                    break;
            }
        });
    }

    private async Task QueueRefreshAsync(string alias, string name)
    {
        if (SourceRefresh.LatestSync(Context.WorkItems, HomeJobKinds.Refresh, alias) is { IsTerminal: false })
            return;
        try
        {
            await Orchestrator.QueueAsync(new(Guid.NewGuid().ToString("N"), "Home", "Refresh home devices",
                Kind: HomeJobKinds.Refresh, ConnectionAlias: alias), Lifetime);
            if (!Lifetime.IsCancellationRequested)
                await Context.JobsChanged.InvokeAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException || IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot queue a Home refresh after adding a device ({FailureType}).", ex.GetType().Name);
            _notice = $"Added {name}. Use Refresh in Home to read its state.";
        }
    }

    private Task CancelConfirmAsync()
    {
        _confirm = null;
        return Task.CompletedTask;
    }

    private Task RemoveAsync(string alias, HomeEntity entity) => WriteAsync(async () =>
    {
        if (await Inputs.RemoveAsync(alias, entity.EntityId, Lifetime))
            _notice = $"Removed {entity.Name}.";
        else
            _error = "That device is no longer chosen.";
        if (_editing?.Entity.EntityId == entity.EntityId && _editing?.Alias == alias)
            _editing = null;
    });

    private Task EditRoomAsync(string alias, HomeEntity entity)
    {
        _editing = (alias, entity);
        _room = entity.Room ?? "";
        return Task.CompletedTask;
    }

    private Task CancelRoomAsync()
    {
        _editing = null;
        return Task.CompletedTask;
    }

    private Task SaveRoomAsync()
    {
        if (_editing is not { } editing) return Task.CompletedTask;
        var room = _room.Trim();
        if (room.Length > HomeLimits.MaxRoomLength)
        {
            _error = $"Enter a room name up to {HomeLimits.MaxRoomLength} characters.";
            return Task.CompletedTask;
        }
        return WriteAsync(async () =>
        {
            if (await Inputs.SetRoomAsync(editing.Alias, editing.Entity.EntityId, room, Lifetime))
            {
                _notice = $"Moved {editing.Entity.Name} to {(room.Length > 0 ? room : editing.Entity.Area ?? HomeLimits.OtherRoom)}.";
                _editing = null;
            }
            else
                _error = "That device is no longer chosen.";
        });
    }

    private async Task WriteAsync(Func<Task> write)
    {
        if (_writing) return;
        _writing = true;
        _error = _notice = null;
        try
        {
            await write();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (HomeUnavailableException ex)
        {
            _error = Unavailable(ex);
        }
        catch (ArgumentException)
        {
            _error = $"Enter a room name up to {HomeLimits.MaxRoomLength} characters, without line breaks.";
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot update Home devices ({FailureType}).", ex.GetType().Name);
            _error = "Couldn't update your devices. Try again.";
        }
        finally
        {
            _writing = false;
        }
    }

    private static string Unavailable(HomeUnavailableException ex) => ex.Reconnect
        ? "Home Assistant rejected the saved access token. Update it in Accounts."
        : "Home Assistant couldn't be reached. Try again shortly.";

    private bool IsStoreFailure(Exception ex) => Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex);
}
