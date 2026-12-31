using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Components.Panes;
using TayOs.Components.Panes.News;
using TayOs.Models;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Panes.Tests.News;

[Trait("Category", "Unit")]
public sealed class GroupedNewsDigestStateTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid OtherOwner = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly NewsPreferenceChange Boost = new(NewsPreferenceKind.Topic, "transit", NewsPreferenceWeight.Boost);
    private static readonly NewsPreference Preference = new(NewsPreferenceKind.Topic, "transit", NewsPreferenceWeight.Boost);

    [Fact]
    public async Task ALoadFailureIsReported()
    {
        // Arrange
        var store = new Store { Read = (_, _) => Task.FromException<NewsGroupedDigest?>(new UnavailableException()) };
        using var state = CreateState(store);

        // Act
        await state.UpdateAsync(Owner, null);

        // Assert
        Assert.True(state.LoadFailed);
        Assert.False(state.Loading);
        Assert.Null(state.Digest);
    }

    [Fact]
    public async Task APendingRetryShowsLoadingInsteadOfTheFailure()
    {
        // Arrange
        var retry = new TaskCompletionSource<NewsGroupedDigest?>();
        using var state = await FailedStateAsync(retry.Task);

        // Act
        var loading = state.ReloadAsync();

        // Assert
        Assert.True(state.Loading);
        Assert.False(state.LoadFailed);
        retry.SetResult(null);
        await loading;
    }

    [Fact]
    public async Task RetryRecoversFromLoadFailureAndOnlyNewCompletedJobsReload()
    {
        // Arrange
        var digest = DigestAt(Now);
        using var state = await FailedStateAsync(Task.FromResult<NewsGroupedDigest?>(digest));

        // Act
        await state.ReloadAsync();

        // Assert
        Assert.False(state.Loading);
        Assert.False(state.LoadFailed);
        Assert.Same(digest, state.Digest);
    }

    [Theory]
    [InlineData(null, WorkItemStatus.Completed, "first", WorkItemStatus.Running, false)]
    [InlineData("first", WorkItemStatus.Running, "first", WorkItemStatus.Completed, true)]
    [InlineData("first", WorkItemStatus.Completed, "first", WorkItemStatus.Completed, false)]
    [InlineData("first", WorkItemStatus.Completed, "second", WorkItemStatus.Completed, true)]
    public async Task OnlyNewlyCompletedJobsReloadTheDigest(
        string? priorJob, WorkItemStatus priorStatus, string job, WorkItemStatus status, bool reloads)
    {
        // Arrange
        var store = new Store();
        using var state = CreateState(store);
        await state.UpdateAsync(Owner, null);
        if (priorJob is not null)
            await state.UpdateAsync(Owner, Job(priorJob, priorStatus));
        var readsBefore = store.Reads;

        // Act
        await state.UpdateAsync(Owner, Job(job, status));

        // Assert
        Assert.Equal(readsBefore + (reloads ? 1 : 0), store.Reads);
    }

    [Fact]
    public async Task SupersededCompletionCannotStopLoadingOrReplaceTheCurrentDigest()
    {
        // Arrange
        var first = new TaskCompletionSource<NewsGroupedDigest?>();
        var second = new TaskCompletionSource<NewsGroupedDigest?>();
        var reads = new Queue<Task<NewsGroupedDigest?>>([first.Task, second.Task]);
        var store = new Store { Read = (_, _) => reads.Dequeue() };
        using var state = CreateState(store);
        var oldLoad = state.UpdateAsync(Owner, Job("first"));
        _ = state.UpdateAsync(Owner, Job("second"));

        // Act
        first.SetResult(DigestAt(Now.AddDays(-1)));
        await oldLoad;

        // Assert
        Assert.True(state.Loading);
        Assert.Null(state.Digest);
    }

    [Fact]
    public async Task TheCurrentLoadCompletesAfterASupersededOne()
    {
        // Arrange
        var first = new TaskCompletionSource<NewsGroupedDigest?>();
        var second = new TaskCompletionSource<NewsGroupedDigest?>();
        var reads = new Queue<Task<NewsGroupedDigest?>>([first.Task, second.Task]);
        var store = new Store { Read = (_, _) => reads.Dequeue() };
        using var state = CreateState(store);
        var oldLoad = state.UpdateAsync(Owner, Job("first"));
        var newLoad = state.UpdateAsync(Owner, Job("second"));
        first.SetResult(DigestAt(Now.AddDays(-1)));
        await oldLoad;
        var latest = DigestAt(Now);

        // Act
        second.SetResult(latest);
        await newLoad;

        // Assert
        Assert.False(state.Loading);
        Assert.Same(latest, state.Digest);
    }

    [Fact]
    public async Task OwnerChangeCancelsTheInFlightLoadAndSave()
    {
        // Arrange
        using var scenario = await OwnerSwitch.StartAsync();

        // Act
        await scenario.State.UpdateAsync(OtherOwner, null);

        // Assert
        Assert.True(scenario.ReadToken.IsCancellationRequested);
        Assert.True(scenario.SaveToken.IsCancellationRequested);
        Assert.Null(scenario.State.Digest);
        Assert.Empty(scenario.State.Preferences!);
        Assert.False(scenario.State.Saving);
    }

    [Fact]
    public async Task ReturningToTheOwnerRejectsWritesUntilTheCancelledSaveSettles()
    {
        // Arrange
        using var scenario = await OwnerSwitch.StartAsync();
        await scenario.State.UpdateAsync(OtherOwner, null);
        scenario.Store.CurrentUser = Owner;
        await scenario.State.UpdateAsync(Owner, null);

        // Act
        await scenario.State.ChangeAsync(Boost, () => scenario.Added = true);

        // Assert
        Assert.True(scenario.State.Saving);
        Assert.Equal(1, scenario.Store.Sets);
        Assert.False(scenario.Added);
    }

    [Fact]
    public async Task OwnerChangeCancelsLoadAndSaveAndIgnoresTheirLateResultsEvenWhenReturningToTheOwner()
    {
        // Arrange
        using var scenario = await OwnerSwitch.StartAsync();
        await scenario.State.UpdateAsync(OtherOwner, null);
        scenario.Store.CurrentUser = Owner;
        await scenario.State.UpdateAsync(Owner, null);

        // Act
        scenario.OldRead.SetResult(DigestAt(Now.AddDays(-1)));
        scenario.OldSave.SetResult(false);
        await Task.WhenAll(scenario.OldLoad, scenario.Saving);

        // Assert
        Assert.False(scenario.State.Saving);
        Assert.Same(scenario.Current, scenario.State.Digest);
        Assert.Equal(Preference, Assert.Single(scenario.State.Preferences!));
        Assert.Null(scenario.State.PreferenceError);
        Assert.False(scenario.Added);
    }

    [Fact]
    public async Task DisposeCancelsInFlightOperationsAndPreventsFurtherCalls()
    {
        // Arrange
        var store = new Store();
        using var state = CreateState(store);
        await state.UpdateAsync(Owner, null);
        var readToken = CancellationToken.None;
        var resetToken = CancellationToken.None;
        store.Read = async (_, ct) =>
        {
            readToken = ct;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        };
        store.Reset = (_, ct) =>
        {
            resetToken = ct;
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };
        var load = state.ReloadAsync();
        var reset = state.ResetAsync();

        // Act
        state.Dispose();

        // Assert
        await Task.WhenAll(load, reset).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(readToken.IsCancellationRequested);
        Assert.True(resetToken.IsCancellationRequested);
        Assert.False(state.LoadFailed);
        Assert.Null(state.PreferenceError);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("reload")]
    [InlineData("reset")]
    public async Task ADisposedStateIgnoresFurtherCalls(string call)
    {
        // Arrange
        var store = new Store();
        using var state = CreateState(store);
        await state.UpdateAsync(Owner, null);
        state.Dispose();

        // Act
        await (call switch
        {
            "update" => state.UpdateAsync(OtherOwner, null),
            "reload" => state.ReloadAsync(),
            _ => state.ResetAsync(),
        });

        // Assert
        Assert.Equal(1, store.Reads);
        Assert.Equal(0, store.Resets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusySaveRejectsOverlappingWrites(bool reset)
    {
        // Arrange
        var store = new Store { Set = (_, _) => new TaskCompletionSource<bool>().Task };
        using var state = CreateState(store);
        await state.UpdateAsync(Owner, null);
        var additions = 0;
        _ = state.ChangeAsync(Boost, () => additions++);

        // Act
        await (reset ? state.ResetAsync() : state.ChangeAsync(Boost, () => additions++));

        // Assert
        Assert.True(state.Saving);
        Assert.Equal(1, store.Sets);
        Assert.Equal(0, store.Resets);
    }

    [Fact]
    public async Task AFailedSaveReportsUnavailableWithoutAdding()
    {
        // Arrange
        var pending = new TaskCompletionSource<bool>();
        var store = new Store { Set = (_, _) => pending.Task };
        using var state = CreateState(store);
        await state.UpdateAsync(Owner, null);
        var additions = 0;
        var save = state.ChangeAsync(Boost, () => additions++);

        // Act
        pending.SetException(new UnavailableException());
        await save;

        // Assert
        Assert.False(state.Saving);
        Assert.Equal(GroupedNewsDigestState.PreferenceFailure.Unavailable, state.PreferenceError);
        Assert.Equal(0, additions);
    }

    [Fact]
    public async Task BusySaveRejectsOverlappingWritesAndFailureAllowsRecovery()
    {
        // Arrange
        var store = new Store { Set = (_, _) => Task.FromException<bool>(new UnavailableException()) };
        using var state = CreateState(store);
        await state.UpdateAsync(Owner, null);
        var additions = 0;
        await state.ChangeAsync(Boost, () => additions++);
        store.Set = (_, _) => Task.FromResult(true);
        store.List = (_, _) => Task.FromResult<IReadOnlyList<NewsPreference>>([Preference]);

        // Act
        await state.ChangeAsync(Boost, () => additions++);

        // Assert
        Assert.False(state.Saving);
        Assert.Null(state.PreferenceError);
        Assert.Equal(1, additions);
        Assert.Equal(Preference, Assert.Single(state.Preferences!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshThatReadPreferencesDuringASaveUsesTheSavedList(bool readFails)
    {
        // Arrange
        var pendingSave = new TaskCompletionSource<bool>();
        var stalePreferences = new TaskCompletionSource<IReadOnlyList<NewsPreference>>();
        var store = new Store { Set = (_, _) => pendingSave.Task };
        using var state = CreateState(store);
        await state.UpdateAsync(Owner, null);
        var save = state.ChangeAsync(Boost, () => { });
        var digest = DigestAt(Now);
        store.Read = (_, _) => Task.FromResult<NewsGroupedDigest?>(digest);
        store.List = (_, _) => stalePreferences.Task;
        var refresh = state.UpdateAsync(Owner, Job("new"));
        store.List = (_, _) => Task.FromResult<IReadOnlyList<NewsPreference>>([Preference]);
        pendingSave.SetResult(true);
        await save;

        // Act
        if (readFails)
        {
            stalePreferences.SetException(new UnavailableException());
        }
        else
        {
            stalePreferences.SetResult([]);
        }
        await refresh;

        // Assert
        Assert.False(state.LoadFailed);
        Assert.Same(digest, state.Digest);
        Assert.Equal(Preference, Assert.Single(state.Preferences!));
    }

    private static async Task<GroupedNewsDigestState> FailedStateAsync(Task<NewsGroupedDigest?> retry)
    {
        var attempt = 0;
        var store = new Store
        {
            Read = (_, _) => ++attempt == 1 ? Task.FromException<NewsGroupedDigest?>(new UnavailableException()) : retry,
        };
        var state = CreateState(store);
        await state.UpdateAsync(Owner, null);
        return state;
    }

    private sealed class OwnerSwitch : IDisposable
    {
        public Store Store { get; } = new();
        public GroupedNewsDigestState State { get; }
        public TaskCompletionSource<NewsGroupedDigest?> OldRead { get; } = new();
        public TaskCompletionSource<bool> OldSave { get; } = new();
        public NewsGroupedDigest Current { get; } = DigestAt(Now);
        public CancellationToken ReadToken { get; private set; }
        public CancellationToken SaveToken { get; private set; }
        public Task OldLoad { get; private set; } = Task.CompletedTask;
        public Task Saving { get; private set; } = Task.CompletedTask;
        public bool Added { get; set; }

        private OwnerSwitch() => State = CreateState(Store);

        // Starts a load and a save for Owner, then makes the store answer as the newly signed-in user.
        public static async Task<OwnerSwitch> StartAsync()
        {
            var scenario = new OwnerSwitch();
            await scenario.State.UpdateAsync(Owner, null);
            scenario.Store.Read = (_, ct) =>
            {
                scenario.ReadToken = ct;
                return scenario.OldRead.Task;
            };
            scenario.Store.Set = (_, ct) =>
            {
                scenario.SaveToken = ct;
                return scenario.OldSave.Task;
            };
            scenario.OldLoad = scenario.State.ReloadAsync();
            scenario.Saving = scenario.State.ChangeAsync(Boost, () => scenario.Added = true);
            scenario.Store.Read = (owner, _) => Task.FromResult(owner == Owner ? scenario.Current : null);
            scenario.Store.List = (owner, _) =>
                Task.FromResult<IReadOnlyList<NewsPreference>>(owner == Owner ? [Preference] : []);
            scenario.Store.CurrentUser = OtherOwner;
            return scenario;
        }

        public void Dispose() => State.Dispose();
    }

    private static GroupedNewsDigestState CreateState(Store store) => new(store, store, new Failures(), NullLogger.Instance);

    private static NewsGroupedDigest DigestAt(DateTimeOffset end) => new(end.AddDays(-1), end, "fixture", "v1", [], false);

    private static WorkItemProgress Job(string id, WorkItemStatus status = WorkItemStatus.Completed) =>
        new(id, "news", "Refresh News digest", status, status == WorkItemStatus.Completed ? 100 : 50, "", Now, [], [], NewsJobKinds.DigestNews);

    private sealed class Store : INewsGroupedDigestReader, INewsPreferenceSettings
    {
        public Func<Guid, CancellationToken, Task<NewsGroupedDigest?>> Read { get; set; } =
            (_, _) => Task.FromResult<NewsGroupedDigest?>(null);
        public Func<Guid, CancellationToken, Task<IReadOnlyList<NewsPreference>>> List { get; set; } =
            (_, _) => Task.FromResult<IReadOnlyList<NewsPreference>>([]);
        public Func<Guid, CancellationToken, Task<bool>> Set { get; set; } = (_, _) => Task.FromResult(true);
        public Func<Guid, CancellationToken, Task> Reset { get; set; } = (_, _) => Task.CompletedTask;
        /// <summary>The signed-in user the real store is scoped to.</summary>
        public Guid CurrentUser { get; set; } = Owner;
        public int Reads { get; private set; }
        public int Sets { get; private set; }
        public int Resets { get; private set; }

        public Task<NewsGroupedDigest?> ReadLatestAsync(CancellationToken ct)
        {
            Reads++;
            return Read(CurrentUser, ct);
        }

        public Task<IReadOnlyList<NewsPreference>> ListAsync(CancellationToken ct) => List(CurrentUser, ct);

        public Task<bool> SetAsync(NewsPreferenceKind kind, string value, NewsPreferenceWeight? weight, CancellationToken ct)
        {
            Sets++;
            return Set(CurrentUser, ct);
        }

        public Task ResetAsync(CancellationToken ct)
        {
            Resets++;
            return Reset(CurrentUser, ct);
        }
    }

    private sealed class UnavailableException : Exception;

    private sealed class Failures : IPaneFailures
    {
        public bool IsSavedDataUnavailable(Exception exception) => exception is UnavailableException;
        public bool IsTransient(Exception exception) => false;
    }
}
