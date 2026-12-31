using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Photos.Tests;

[Trait("Category", "Unit")]
public sealed class PhotoAgentToolTests
{
    private const string Alias = "private-library";

    [Theory]
    [InlineData(null, 5)]
    [InlineData(10, 10)]
    public async Task AlbumsAreBoundedAndExposeOnlyUntrustedTitlesAndCounts(int? limit, int expectedCount)
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        var title = new string('\u6620', 160);
        host.Server.Albums.AddRange(Enumerable.Range(1, 12)
            .Select(i => new PhotoAlbum($"private-id-{i}", $"\n{title}\u202eextra", i, "private-cover")));
        var tool = Resolve(owner);
        var source = await SelectAsync(owner, tool);

        // Act
        var result = await ReadAsync(owner, tool, source, new { limit });

        // Assert
        Assert.Null(tool.ImageOptIn);
        Assert.Equal(12 - expectedCount, result.GetProperty("omitted").GetInt32());
        Assert.Equal(expectedCount, Items(result).Length);
        Assert.All(Items(result), item =>
        {
            Assert.Equal(["title", "date", "count"], item.EnumerateObject().Select(property => property.Name));
            Assert.Equal(title, item.GetProperty("title").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("date").ValueKind);
            Assert.InRange(item.GetProperty("count").GetInt32(), 1, 12);
        });
        Assert.True(Encoding.UTF8.GetByteCount(result.GetRawText()) <= 16 * 1024);
        Assert.Empty(host.Server.PageReads);
        Assert.Empty(host.Server.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AUrlAnywhereInAnAlbumTitleIsNotSharedByEitherReader(bool preRead)
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        host.Server.Albums.AddRange([
            new("late-url", new string('A', 210) + " ht\rtps://immich.local/albums/private", 3),
            new("relative-url", "[Open](albums/private-id)", 2),
            new("custom-scheme", "immich:/albums/private-id", 1),
            new("after-truncation", new string('A', 156) + "a.ab1", 0)
        ]);
        var tool = Resolve(owner);
        var source = await SelectAsync(owner, tool);

        // Act
        var titles = preRead
            ? (await BriefingAsync(owner, tool, source)).Select(item => item.Excerpt.Title).ToArray()
            : Items(await ReadAsync(owner, tool, source, new { })).Select(item => item.GetProperty("title").GetString()).ToArray();

        // Assert
        Assert.Equal(4, titles.Length);
        Assert.All(titles, title => Assert.Equal("Untitled album", title));
    }

    [Fact]
    public async Task AddingPhotosTwiceRegistersOneTool()
    {
        // Arrange
        await using var host = new TayOsTestHost();

        // Act
        var services = host.Configure(builder => builder.AddPhotos().AddPhotos()).Services;

        // Assert
        Assert.Single(services.GetKeyedServices<AgentToolRegistration>("tayos.photos"));
    }

    [Fact]
    public async Task MemoriesUseOnlyTheSelectedAccountsCurrentSavedSampleWithoutAProviderRead()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync(Alias, "other-account");
        host.Clock.Advance(TimeSpan.FromHours(7));
        owner.UseTimeZone(TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"));
        owner.Store.Seed(Alias, PhotosTestHost.Today, new(2020, [new("private-old")]),
            new(2024, [.. Enumerable.Repeat(new MemoryPhoto("private-key", "private-hash"), 6)]));
        owner.Store.Seed("other-account", PhotosTestHost.Today, new PhotoMemory(2025, [new("private-other")]));
        var tool = Resolve(owner);
        var source = await SelectAsync(owner, tool);

        // Act
        var result = await ReadAsync(owner, tool, source, new { list = "memories", limit = 1 });

        // Assert
        var item = Assert.Single(Items(result));
        Assert.Equal(["title", "date", "count"], item.EnumerateObject().Select(property => property.Name));
        Assert.Equal("On this day", item.GetProperty("title").GetString());
        Assert.Equal("2024-12-30", item.GetProperty("date").GetString());
        Assert.Equal(4, item.GetProperty("count").GetInt32());
        Assert.Equal(1, result.GetProperty("omitted").GetInt32());
        Assert.Empty(host.Server.Reads);
        Assert.Equal(0, host.Server.AlbumReads);
    }

    [Fact]
    public async Task PreReadSharesAtMostFiveOfEachListWithoutLinksOrProviderReferences()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        host.Server.Albums.AddRange(Enumerable.Range(1, 6).Select(i => new PhotoAlbum($"private-album-{i}", $"Album {i}", i)));
        owner.Store.Seed(Alias, PhotosTestHost.Today, [.. Enumerable.Range(2018, 6)
            .Select(year => new PhotoMemory(year, [new("private-photo-key", "private-placeholder")]))]);
        var tool = Resolve(owner);
        var source = await SelectAsync(owner, tool);

        // Act
        var items = await BriefingAsync(owner, tool, source);

        // Assert
        Assert.Equal(10, items.Length);
        var albums = items.Take(5).ToArray();
        Assert.Equal("Album 1", albums[0].Excerpt.Title);
        Assert.Equal("Album items: 1. Partial sample. Additional albums not shown: 1.", albums[0].Excerpt.Excerpt);
        Assert.All(albums, item => Assert.Null(item.Excerpt.Timestamp));
        var memories = items.Skip(5).ToArray();
        Assert.Equal(new DateTimeOffset(2023, 12, 30, 0, 0, 0, TimeSpan.Zero), memories[0].Excerpt.Timestamp);
        Assert.Equal("Saved sample photos: 1. Partial sample. Additional memories not shown: 1.", memories[0].Excerpt.Excerpt);
        Assert.All(items, item => Assert.Null(item.Link));
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(items), StringComparison.Ordinal);
        Assert.Empty(host.Server.Reads);
    }

    [Theory]
    [InlineData("albums", false)]
    [InlineData("memories", false)]
    [InlineData(null, true)]
    public async Task BothReadersRefuseARevokedPhotosGrantBeforeProviderIo(string? list, bool preRead)
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        owner.Store.Seed(Alias, PhotosTestHost.Today, new PhotoMemory(2020, [new("private")]));
        var tool = Resolve(owner);
        var source = await SelectAsync(owner, tool);
        owner.RevokePhotos(Alias);

        // Act
        Func<Task> read = () => preRead ? BriefingAsync(owner, tool, source) : ReadAsync(owner, tool, source, new { list });

        // Assert
        await Assert.ThrowsAsync<AgentToolAccessException>(read);
        Assert.Equal(0, host.Server.AlbumReads);
        Assert.Empty(host.Server.Reads);
    }

    [Fact]
    public async Task StaleMemoriesDoNotReachTheTool()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        owner.Store.Seed(Alias, PhotosTestHost.Today.AddDays(-1), new PhotoMemory(2020, [new("private-old")]));
        var tool = Resolve(owner);
        var source = await SelectAsync(owner, tool);

        // Act
        var result = await ReadAsync(owner, tool, source, new { list = "memories" });

        // Assert
        Assert.Empty(Items(result));
        Assert.Empty(host.Server.Reads);
    }

    [Fact]
    public async Task PhotosCannotBeReadAfterTheOwnerDeniesModelUse()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        var tool = Resolve(owner);
        var source = await SelectAsync(owner, tool);
        owner.User.Account(Alias)!.Features.Set(new AccountDataUse(ModelUse.Never));

        // Act
        Func<Task> read = () => BriefingAsync(owner, tool, source);

        // Assert
        await Assert.ThrowsAsync<AgentToolAccessException>(read);
        Assert.Equal(0, host.Server.AlbumReads);
    }

    [Theory]
    [InlineData("recent", 1)]
    [InlineData("albums", 11)]
    public async Task InvalidListOrLimitIsRejectedBeforeProviderIo(string list, int limit)
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        var tool = Resolve(owner);
        var source = await SelectAsync(owner, tool);

        // Act
        Func<Task> read = () => ReadAsync(owner, tool, source, new { list, limit });

        // Assert
        await Assert.ThrowsAsync<AgentToolContractException>(read);
        Assert.Equal(0, host.Server.AlbumReads);
    }

    private static AgentToolRegistration Resolve(PhotosTestHost.Owner owner) =>
        owner.Services.GetRequiredKeyedService<AgentToolRegistration>("tayos.photos");

    private static async Task<AgentToolResource> SelectAsync(PhotosTestHost.Owner owner, AgentToolRegistration tool)
    {
        var scope = Assert.IsAssignableFrom<AgentToolScopeProvider<AgentAccountResource<IPhotoLibraryFeature>>>(
            owner.User.GetAgentToolScope(tool.ResourceType));
        Assert.Contains(await scope.ListAsync(default), option => option.Value == Alias);
        return Assert.IsType<AgentAccountResource<IPhotoLibraryFeature>>(
            (await scope.ResolveAsync(owner.User.Id, Alias, default))?.Resource);
    }

    private static Task<JsonElement> ReadAsync(PhotosTestHost.Owner owner, AgentToolRegistration tool, AgentToolResource source,
        object arguments) => tool.ReadAsync(owner.Services.GetRequiredService<IAgentToolHandlerResolver>(), owner.User,
        source, JsonSerializer.SerializeToElement(arguments), default);

    private static Task<AgentReadItem[]> BriefingAsync(PhotosTestHost.Owner owner, AgentToolRegistration tool, AgentToolResource source) =>
        tool.ReadBriefingAsync(owner.Services.GetRequiredService<IAgentToolHandlerResolver>(), owner.User, source, default);

    private static JsonElement[] Items(JsonElement result) => result.GetProperty("untrustedSourceItems").EnumerateArray().ToArray();
}
