using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Home;
using TayOs.Home;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Panes.Tests.Home;

internal static class HomeFakes
{
    public static readonly DateTimeOffset Now = new(2026, 12, 30, 18, 0, 0, TimeSpan.Zero);

    public static BunitContext CreateContext(Guid owner, HomeInputs inputs, IAgentOrchestratorService jobs, out FakeOwnerChanges changes)
    {
        var ui = new BunitContext();
        changes = new FakeOwnerChanges(owner);
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddLogging()
            .AddSingleton<IOwnerChanges>(changes)
            .AddSingleton<IHomePaneInputs>(inputs)
            .AddSingleton<IErrorBoundaryLogger, FailOnControlError>()
            .AddSingleton(jobs)
            .AddSingleton(Substitute.For<IPaneFailures>())
            .AddSingleton<TimeProvider>(new FakeTimeProvider(Now))
            .AddSingleton(new PaneRoutes([new HomePaneView(), new HomeDevicesPaneView(),
                new TayOs.Components.Panes.Settings.ConnectionsPaneView()]));
        ui.AddCurrentUser();
        return ui;
    }

    public static HomeEntity Entity(string id, string name, string? room, HomeEntityState? state,
        HomeEntitySensitivity sensitivity = HomeEntitySensitivity.None, string? area = null) =>
        new("house", id, name, id[..id.IndexOf('.')], room, sensitivity, state, area);

    public static HomeEntityState Value(string value, string? unit = null, TimeSpan? changed = null, TimeSpan? read = null,
        HomeSourceStatus status = HomeSourceStatus.Fresh) =>
        new(HomeReadingKind.Value, value, unit, changed is { } age ? Now - age : null, Now - (read ?? TimeSpan.FromMinutes(1)), status);

    public static HomeEntityState Reading(HomeReadingKind kind, TimeSpan? read = null) =>
        new(kind, null, null, null, Now - (read ?? TimeSpan.FromMinutes(1)), HomeSourceStatus.Fresh);

    public static HomeAccountEntities Account(params HomeEntity[] entities) => new("house", "House", entities);

    public static HomeAccountEntities Cabin() => new("cabin", "Cabin", []);

    private sealed class FailOnControlError : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception) => ValueTask.FromException(exception);
    }
}

internal sealed class HomeInputs(params HomeAccountEntities[] accounts) : IHomePaneInputs
{
    public HomePaneData Data { get; set; } = new(accounts, []);
    public IReadOnlyList<HomeEntityMatch> Matches { get; set; } = [];
    public Exception? SearchFailure { get; set; }
    public TaskCompletionSource? SearchGate { get; set; }
    public HomeAddResult AddResult { get; set; } = HomeAddResult.Added;
    public int Reads { get; private set; }
    public List<(string Alias, string Query)> Searches { get; } = [];
    public List<(string Alias, string EntityId, bool Confirmed)> Adds { get; } = [];
    public List<(string Alias, string EntityId)> Removes { get; } = [];
    public List<(string Alias, string EntityId, string? Room)> Rooms { get; } = [];

    public Task<HomePaneData> ReadAsync(CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(Data);
    }

    public async Task<IReadOnlyList<HomeEntityMatch>> SearchAsync(string alias, string query, CancellationToken ct)
    {
        Searches.Add((alias, query));
        if (SearchGate is { } gate)
            await gate.Task;
        return SearchFailure is { } failure ? throw failure : Matches;
    }

    public Task<HomeAddResult> AddAsync(string alias, string entityId, bool confirmSensitive, CancellationToken ct)
    {
        Adds.Add((alias, entityId, confirmSensitive));
        return Task.FromResult(AddResult);
    }

    public Task<bool> RemoveAsync(string alias, string entityId, CancellationToken ct)
    {
        Removes.Add((alias, entityId));
        return Task.FromResult(true);
    }

    public Task<bool> SetRoomAsync(string alias, string entityId, string? room, CancellationToken ct)
    {
        Rooms.Add((alias, entityId, room));
        return Task.FromResult(true);
    }
}
