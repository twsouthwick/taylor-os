using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Media.Tests;

[Trait("Category", "Unit")]
public sealed class UserMediaTests
{
    private static readonly MediaLibrary Movies = new("movies1", "Movies");
    private static readonly MediaLibrary Shows = new("shows1", "Shows");

    [Fact]
    public async Task TheOverviewHasContinueWatchingAndEachLibrarysRecentTitlesIncludingEmptyLibraries()
    {
        // Arrange
        await using var host = new MediaHost();
        var server = new FakeMediaServer
        {
            ContinueWatching = [Item("a1", "Halfway") with { Progress = 0.5 }],
            Libraries = [Movies, Shows],
            Recent = { [Movies.Id] = [Item("m1", "New movie")], [Shows.Id] = [] }
        };
        var user = await host.OpenAsync(("living-room", server));

        // Act
        var accounts = await user.Media.ReadOverviewAsync(default);

        // Assert
        var account = Assert.Single(accounts);
        Assert.Equal(MediaSourceStatus.Fresh, account.Status);
        Assert.Equal(0.5, Assert.Single(account.ContinueWatching).Progress);
        Assert.Collection(account.Libraries,
            movies => Assert.Equal((Movies, MediaSourceStatus.Fresh, "New movie"), (movies.Library, movies.Status, Assert.Single(movies.Items).Title)),
            shows => Assert.Equal((Shows, MediaSourceStatus.Fresh, 0), (shows.Library, shows.Status, shows.Items.Count)));
    }

    [Fact]
    public async Task ContinueWatchingNeverReadsLibraries()
    {
        // Arrange
        await using var host = new MediaHost();
        var server = new FakeMediaServer { ContinueWatching = [Item("a1", "Halfway")], Libraries = [Movies] };
        var user = await host.OpenAsync(("living-room", server));

        // Act
        var account = Assert.Single(await user.Media.ReadContinueWatchingAsync(default));

        // Assert
        Assert.Single(account.ContinueWatching);
        Assert.Empty(account.Libraries);
        Assert.Equal(["resume"], server.Calls);
    }

    [Fact]
    public async Task UnsafeOrMalformedTitlesAreDroppedAndTextIsCleaned()
    {
        // Arrange
        await using var host = new MediaHost();
        var server = new FakeMediaServer
        {
            ContinueWatching =
            [
                Item("ok", "Clean\u202e\r\n title") with { Progress = 7 },
                Item("bad id", "Space in ID"),
                Item("script", "Script") with { OpenUrl = new Uri("javascript:alert(1)") }
            ]
        };
        var user = await host.OpenAsync(("living-room", server));

        // Act
        var item = Assert.Single(Assert.Single(await user.Media.ReadContinueWatchingAsync(default)).ContinueWatching);

        // Assert
        Assert.Equal(("ok", "Clean title", 1d), (item.Id, item.Title, item.Progress));
    }

    [Theory]
    [InlineData(AccountProviderFailure.Transient, MediaSourceStatus.Unavailable)]
    [InlineData(AccountProviderFailure.ReconnectRequired, MediaSourceStatus.Reconnect)]
    public async Task AnUnavailableServerIsReportedWithoutHidingOtherAccounts(AccountProviderFailure failure, MediaSourceStatus expected)
    {
        // Arrange
        await using var host = new MediaHost();
        var down = new FakeMediaServer { Failure = new AccountProviderException(failure) };
        var up = new FakeMediaServer { ContinueWatching = [Item("a1", "Halfway")] };
        var user = await host.OpenAsync(("a-down", down), ("b-up", up));

        // Act
        var accounts = await user.Media.ReadOverviewAsync(default);

        // Assert
        Assert.Equal([("a-down", expected, 0), ("b-up", MediaSourceStatus.Fresh, 1)],
            accounts.Select(account => (account.Alias, account.Status, account.ContinueWatching.Count)));
    }

    [Fact]
    public async Task ARejectedSignInWhileReadingALibraryMarksTheWholeAccountForReconnect()
    {
        // Arrange
        await using var host = new MediaHost();
        var server = new FakeMediaServer
        {
            ContinueWatching = [Item("a1", "Halfway")],
            Libraries = [Movies, Shows],
            LibraryFailure = new AccountProviderException(AccountProviderFailure.ReconnectRequired)
        };
        var user = await host.OpenAsync(("living-room", server));

        // Act
        var account = Assert.Single(await user.Media.ReadOverviewAsync(default));

        // Assert
        Assert.Equal(MediaSourceStatus.Reconnect, account.Status);
        Assert.Equal(["resume", "libraries", "latest:movies1"], server.Calls);
    }

    [Fact]
    public async Task LibrariesThatMissTheReadDeadlineAreUnavailableAndTheRestStillShow()
    {
        // Arrange
        await using var host = new MediaHost();
        var server = new FakeMediaServer
        {
            ContinueWatching = [Item("a1", "Halfway")],
            Libraries = [Movies, Shows],
            Recent = { [Movies.Id] = [Item("m1", "New movie")] },
            Hangs = Shows.Id
        };
        var user = await host.OpenAsync(("living-room", server));
        var reading = user.Media.ReadOverviewAsync(default);
        await server.Hung.Task;

        // Act
        host.Clock.Advance(MediaLimits.ReadDeadline);
        var account = Assert.Single(await reading);

        // Assert
        Assert.Single(account.ContinueWatching);
        Assert.Equal([MediaSourceStatus.Fresh, MediaSourceStatus.Unavailable], account.Libraries.Select(library => library.Status));
        Assert.Single(account.Libraries[0].Items);
    }

    [Fact]
    public async Task AnOwnerWithoutAMediaSourceHasNoAccounts()
    {
        // Arrange
        await using var host = new MediaHost();
        var user = await host.OpenAsync();

        // Act
        var accounts = await user.Media.ReadOverviewAsync(default);

        // Assert
        Assert.Empty(accounts);
    }

    private static MediaItem Item(string id, string title) =>
        new(id, title, MediaItemKind.Movie, new Uri($"https://media.example.test/web/#/details?id={id}"));

    private sealed class MediaHost : IAsyncDisposable
    {
        private readonly TayOsTestHost _host = new();

        public MediaHost() => _host.With<TimeProvider>(Clock).Configure(builder => builder.AddMedia());

        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 30, 18, 0, 0, TimeSpan.Zero));

        public async Task<ITayOsUser> OpenAsync(params (string Alias, FakeMediaServer Server)[] accounts)
        {
            var user = await _host.OpenUserAsync(Guid.NewGuid());
            foreach (var (alias, server) in accounts)
            {
                var account = Substitute.For<IConnectedAccount>();
                var features = new FeatureCollection();
                features.Set<IMediaLibraryReader>(server);
                account.Alias.Returns(alias);
                account.DisplayName.Returns(alias);
                account.Features.Returns(features);
                user.Features.SetKeyed<IConnectedAccount>(alias, account);
            }
            return user;
        }

        public ValueTask DisposeAsync() => _host.DisposeAsync();
    }

    private sealed class FakeMediaServer : IMediaLibraryReader
    {
        public IReadOnlyList<MediaItem> ContinueWatching { get; init; } = [];
        public IReadOnlyList<MediaLibrary> Libraries { get; init; } = [];
        public Dictionary<string, IReadOnlyList<MediaItem>> Recent { get; } = [];
        public Exception? Failure { get; init; }
        public string? Hangs { get; init; }
        public Exception? LibraryFailure { get; init; }
        public TaskCompletionSource Hung { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Calls { get; } = [];

        public Task<IReadOnlyList<MediaItem>> ReadContinueWatchingAsync(int limit, CancellationToken ct)
        {
            Calls.Add("resume");
            return Failure is { } failure ? Task.FromException<IReadOnlyList<MediaItem>>(failure) : Task.FromResult(ContinueWatching);
        }

        public Task<IReadOnlyList<MediaLibrary>> ReadLibrariesAsync(CancellationToken ct)
        {
            Calls.Add("libraries");
            return Failure is { } failure ? Task.FromException<IReadOnlyList<MediaLibrary>>(failure) : Task.FromResult(Libraries);
        }

        public async Task<IReadOnlyList<MediaItem>> ReadRecentlyAddedAsync(string libraryId, int limit, CancellationToken ct)
        {
            Calls.Add($"latest:{libraryId}");
            if (LibraryFailure is { } failure)
                throw failure;
            if (libraryId == Hangs)
            {
                Hung.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return Recent.GetValueOrDefault(libraryId, []);
        }
    }
}
