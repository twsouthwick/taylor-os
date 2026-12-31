using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Images;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Media.Tests;

[Trait("Category", "Unit")]
public sealed class MediaAgentToolTests
{
    private const string Alias = "den";
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 18, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, 5)]
    [InlineData(3, 3)]
    [InlineData(10, 10)]
    public async Task ContinueWatchingReturnsAtMostTheRequestedTenItems(int? limit, int expected)
    {
        // Arrange
        await using var host = await ToolHost.CreateAsync(new Reader
        {
            ContinueWatching = [.. Enumerable.Range(0, 25).Select(index => Item($"c{index}", $"Title {index}") with { Progress = 0.5 })]
        });

        // Act
        var items = Items(await host.ReadAsync(new { limit }));

        // Assert
        Assert.Equal(expected, items.Length);
        Assert.All(items, item => Assert.Equal(50, item.GetProperty("progressPercent").GetInt32()));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(11, null)]
    [InlineData(5, "everything")]
    public async Task OutOfRangeLimitsAndUnknownListsAreRejectedBeforeReading(int limit, string? list)
    {
        // Arrange
        var reader = new Reader();
        await using var host = await ToolHost.CreateAsync(reader);

        // Act
        var read = () => host.ReadAsync(new { list, limit });

        // Assert
        await Assert.ThrowsAsync<AgentToolContractException>(read);
        Assert.Empty(reader.Calls);
    }

    [Fact]
    public async Task RecentlyAddedMergesLibrariesNewestFirstWithEpisodeDetails()
    {
        // Arrange
        await using var host = await ToolHost.CreateAsync(new Reader
        {
            Libraries = [new("movies", "Movies"), new("shows", "Shows"), new("empty", "Empty")],
            Recent =
            {
                ["movies"] = [Item("m1", "Old movie") with { AddedAt = Now.AddDays(-5) }, Item("m2", "New movie") with { AddedAt = Now }],
                ["shows"] = [Item("e1", "Pilot") with
                {
                    Kind = MediaItemKind.Episode, SeriesName = "Show\u202e\r\nName", SeasonNumber = 1, EpisodeNumber = 2, AddedAt = Now.AddDays(-1)
                }],
                ["empty"] = []
            }
        });

        // Act
        var items = Items(await host.ReadAsync(new { list = "recently-added", limit = 2 }));

        // Assert
        Assert.Equal(["New movie", "Pilot"], items.Select(item => item.GetProperty("title").GetString()));
        Assert.Equal(("ShowName", 1, 2), (items[1].GetProperty("series").GetString(), items[1].GetProperty("season").GetInt32(),
            items[1].GetProperty("episode").GetInt32()));
        Assert.Equal(Now.AddDays(-1), items[1].GetProperty("addedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task TenItemsWithLongNonLatinTitlesFitTheToolResultBudget()
    {
        // Arrange
        var text = new string('映', 400);
        await using var host = await ToolHost.CreateAsync(new Reader
        {
            ContinueWatching = [.. Enumerable.Range(0, 10).Select(index => Item($"c{index}", text) with
            {
                Kind = MediaItemKind.Episode, SeriesName = text, SeasonNumber = 99, EpisodeNumber = 999, Progress = 0.5, AddedAt = Now
            })]
        });

        // Act
        var result = await host.ReadAsync(new { limit = 10 });

        // Assert
        Assert.Equal(10, Items(result).Length);
        Assert.All(Items(result), item => Assert.Equal(100, item.GetProperty("title").GetString()!.Length));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(result.GetRawText()) <= 16 * 1024);
    }

    [Fact]
    public async Task NoImageLinkOrServerAddressReachesTheModel()
    {
        // Arrange
        await using var host = await ToolHost.CreateAsync(new Reader { ContinueWatching = [Item("c1", "Halfway")] });

        // Act
        var json = (await host.ReadAsync(new { })).GetRawText();

        // Assert
        Assert.Contains("untrustedSourceItems", json, StringComparison.Ordinal);
        Assert.DoesNotContain("media.example.test", json, StringComparison.Ordinal);
        Assert.DoesNotContain("poster", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("url", json, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARevokedGrantOrChangedRevisionStopsTheReadBeforeTheServerIsCalled(bool revoke)
    {
        // Arrange
        var reader = new Reader { ContinueWatching = [Item("c1", "Halfway")] };
        await using var host = await ToolHost.CreateAsync(reader);
        if (revoke)
            host.Grants.Set(Alias, host.Revision, ToolHost.Account(Alias, null));
        else
            host.Grants.Set(Alias, Guid.NewGuid(), ToolHost.Account(Alias, reader));

        // Act
        var read = () => host.ReadAsync(new { });

        // Assert
        await Assert.ThrowsAsync<AgentToolAccessException>(read);
        Assert.Empty(reader.Calls);
    }

    [Fact]
    public async Task ThePickerListsOnlyAccountsThatCanReadMedia()
    {
        // Arrange
        await using var host = await ToolHost.CreateAsync(new Reader());
        var other = ToolHost.Account("mail-only", null);
        host.Grants.Set(other.Alias, Guid.NewGuid(), other);
        host.User.Features.SetKeyed(other.Alias, other);
        var scope = Assert.IsAssignableFrom<AgentToolScopeProvider<AgentAccountResource<IMediaLibraryReader>>>(
            host.User.GetAgentToolScope(typeof(AgentAccountResource<IMediaLibraryReader>)));

        // Act
        var options = await scope.ListAsync(default);

        // Assert
        Assert.Equal([Alias], options.Select(option => option.Value));
    }

    private static JsonElement[] Items(JsonElement result) => [.. result.GetProperty("untrustedSourceItems").EnumerateArray()];

    private static MediaItem Item(string id, string title) =>
        new(id, title, MediaItemKind.Movie, new Uri($"https://media.example.test/web/#/details?id={id}"))
        {
            Poster = new ImageRef(id)
        };

    private sealed class ToolHost : IAsyncDisposable
    {
        private readonly TayOsTestHost _host = new();

        public InMemoryAccountGrants Grants { get; } = new();
        public Guid Revision { get; } = Guid.NewGuid();
        public ITayOsUser User { get; private set; } = null!;

        public static async Task<ToolHost> CreateAsync(Reader reader)
        {
            var test = new ToolHost();
            test._host.With<TimeProvider>(new FakeTimeProvider(Now)).Configure(builder => builder.AddMedia());
            var account = Account(Alias, reader);
            test.Grants.Set(Alias, test.Revision, account);
            test.User = await test._host.OpenUserAsync(Guid.NewGuid(), features => features.Set<IUserAccountGrants>(test.Grants));
            test.User.Features.SetKeyed(Alias, account);
            return test;
        }

        public static IConnectedAccount Account(string alias, IMediaLibraryReader? reader)
        {
            var account = Substitute.For<IConnectedAccount>();
            var features = new FeatureCollection();
            features.Set(reader);
            account.Alias.Returns(alias);
            account.DisplayName.Returns(alias);
            account.Features.Returns(features);
            return account;
        }

        public Task<JsonElement> ReadAsync(object arguments)
        {
            var registration = _host.Services.GetRequiredKeyedService<AgentToolRegistration>("tayos.media");
            var opened = (TayOsTestHost.OpenedUser)User;
            return registration.ReadAsync(opened.Services.GetRequiredService<IAgentToolHandlerResolver>(), User,
                new AgentAccountResource<IMediaLibraryReader>(Alias, Revision), JsonSerializer.SerializeToElement(arguments), default);
        }

        public ValueTask DisposeAsync() => _host.DisposeAsync();
    }

    private sealed class Reader : IMediaLibraryReader
    {
        public IReadOnlyList<MediaItem> ContinueWatching { get; init; } = [];
        public IReadOnlyList<MediaLibrary> Libraries { get; init; } = [];
        public Dictionary<string, IReadOnlyList<MediaItem>> Recent { get; } = [];
        public List<string> Calls { get; } = [];

        public Task<IReadOnlyList<MediaItem>> ReadContinueWatchingAsync(int limit, CancellationToken ct)
        {
            Calls.Add("resume");
            return Task.FromResult(ContinueWatching);
        }

        public Task<IReadOnlyList<MediaLibrary>> ReadLibrariesAsync(CancellationToken ct)
        {
            Calls.Add("libraries");
            return Task.FromResult(Libraries);
        }

        public Task<IReadOnlyList<MediaItem>> ReadRecentlyAddedAsync(string libraryId, int limit, CancellationToken ct)
        {
            Calls.Add($"latest:{libraryId}");
            return Task.FromResult(Recent.GetValueOrDefault(libraryId, []));
        }
    }
}
