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
    public async Task RetryRecoversFromLoadFailureAndOnlyNewCompletedJobsReload()
    {
        var digest = DigestAt(Now);
        var attempt = 0;
        var retry = new TaskCompletionSource<NewsGroupedDigest?>();
        var store = new Store
        {
            Read = (_, _) => ++attempt switch
            {
                1 => Task.FromException<NewsGroupedDigest?>(new UnavailableException()),
                2 => retry.Task,
                _ => Task.FromResult<NewsGroupedDigest?>(digest),
            },
        };
        using var state = CreateState(store);

        await state.UpdateAsync(Owner, null);
        Assert.True(state.LoadFailed);
        Assert.False(state.Loading);
        Assert.Null(state.Digest);

        var loading = state.ReloadAsync();
        Assert.True(state.Loading);
        Assert.False(state.LoadFailed);
        retry.SetResult(digest);
        await loading;
        Assert.False(state.Loading);
        Assert.Same(digest, state.Digest);

        await state.UpdateAsync(Owner, Job("first", WorkItemStatus.Running));
        Assert.Equal(2, attempt);
        await state.UpdateAsync(Owner, Job("first"));
        await state.UpdateAsync(Owner, Job("first"));
        Assert.Equal(3, attempt);
        await state.UpdateAsync(Owner, Job("second"));
        Assert.Equal(4, attempt);
    }

    [Fact]
    public async Task SupersededCompletionCannotStopLoadingOrReplaceTheCurrentDigest()
    {
        var first = new TaskCompletionSource<NewsGroupedDigest?>();
        var second = new TaskCompletionSource<NewsGroupedDigest?>();
        var reads = new Queue<Task<NewsGroupedDigest?>>([first.Task, second.Task]);
        var store = new Store { Read = (_, _) => reads.Dequeue() };
        using var state = CreateState(store);

        var oldLoad = state.UpdateAsync(Owner, Job("first"));
        var newLoad = state.UpdateAsync(Owner, Job("second"));
        first.SetResult(DigestAt(Now.AddDays(-1)));
        await oldLoad;
        Assert.True(state.Loading);
        Assert.Null(state.Digest);

        var latest = DigestAt(Now);
        second.SetResult(latest);
        await newLoad;
        Assert.False(state.Loading);
        Assert.Same(latest, state.Digest);
    }

    [Fact]
    public async Task OwnerChangeCancelsLoadAndSaveAndIgnoresTheirLateResultsEvenWhenReturningToTheOwner()
    {
        var oldRead = new TaskCompletionSource<NewsGroupedDigest?>();
        var oldSave = new TaskCompletionSource<bool>();
        var readToken = CancellationToken.None;
        var saveToken = CancellationToken.None;
        var current = DigestAt(Now);
        var store = new Store();
        using var state = CreateState(store);
        await state.UpdateAsync(Owner, null);
        store.Read = (_, ct) =>
        {
            readToken = ct;
            return oldRead.Task;
        };
        store.Set = (_, ct) =>
        {
            saveToken = ct;
            return oldSave.Task;
        };
        var oldLoad = state.ReloadAsync();
        var added = false;
        var saving = state.ChangeAsync(Boost, () => added = true);

        store.Read = (owner, _) => Task.FromResult(owner == Owner ? current : null);
        store.List = (owner, _) => Task.FromResult<IReadOnlyList<NewsPreference>>(owner == Owner ? [Preference] : []);
        store.CurrentUser = OtherOwner;
        await state.UpdateAsync(OtherOwner, null);
        Assert.True(readToken.IsCancellationRequested);
        Assert.True(saveToken.IsCancellationRequested);
        Assert.Null(state.Digest);
        Assert.Empty(state.Preferences!);
        Assert.False(state.Saving);

        store.CurrentUser = Owner;
        await state.UpdateAsync(Owner, null);
        Assert.True(state.Saving);
        await state.ChangeAsync(Boost, () => added = true);
        Assert.Equal(1, store.Sets);
        oldRead.SetResult(DigestAt(Now.AddDays(-1)));
        oldSave.SetResult(false);
        await Task.WhenAll(oldLoad, saving);
        Assert.False(state.Saving);
        Assert.Same(current, state.Digest);
        Assert.Equal(Preference, Assert.Single(state.Preferences!));
        Assert.Null(state.PreferenceError);
        Assert.False(added);
    }

    [Fact]
    public async Task DisposeCancelsInFlightOperationsAndPreventsFurtherCalls()
    {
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
        state.Dispose();
        await Task.WhenAll(load, reset).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(readToken.IsCancellationRequested);
        Assert.True(resetToken.IsCancellationRequested);
        Assert.False(state.LoadFailed);
        Assert.Null(state.PreferenceError);

        await state.UpdateAsync(OtherOwner, null);
        await state.ReloadAsync();
        await state.ResetAsync();
        Assert.Equal(2, store.Reads);
        Assert.Equal(1, store.Resets);
    }

    [Fact]
    public async Task BusySaveRejectsOverlappingWritesAndFailureAllowsRecovery()
    {
        var pending = new TaskCompletionSource<bool>();
        var store = new Store { Set = (_, _) => pending.Task };
        using var state = CreateState(store);
        await state.UpdateAsync(Owner, null);
        var additions = 0;

        var save = state.ChangeAsync(Boost, () => additions++);
        Assert.True(state.Saving);
        await state.ChangeAsync(Boost, () => additions++);
        await state.ResetAsync();
        Assert.Equal(1, store.Sets);
        Assert.Equal(0, store.Resets);
        pending.SetException(new UnavailableException());
        await save;
        Assert.False(state.Saving);
        Assert.Equal(GroupedNewsDigestState.PreferenceFailure.Unavailable, state.PreferenceError);
        Assert.Equal(0, additions);

        store.Set = (_, _) => Task.FromResult(true);
        store.List = (_, _) => Task.FromResult<IReadOnlyList<NewsPreference>>([Preference]);
        await state.ChangeAsync(Boost, () => additions++);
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
        if (readFails)
        {
            stalePreferences.SetException(new UnavailableException());
        }
        else
        {
            stalePreferences.SetResult([]);
        }
        await refresh;
        Assert.False(state.LoadFailed);
        Assert.Same(digest, state.Digest);
        Assert.Equal(Preference, Assert.Single(state.Preferences!));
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
