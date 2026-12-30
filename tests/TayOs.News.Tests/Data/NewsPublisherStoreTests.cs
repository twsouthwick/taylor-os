using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class NewsPublisherStoreTests(PostgresFixture postgres)
{
    private const string Origin = "https://custom.example.test";
    private const string Second = "https://second.example.test";
    private const string Moved = "https://moved.example.test";
    private const int MaxPublishers = 25;

    [PostgresFact]
    public async Task EachOwnersPublishersHaveUniqueOriginsAreCappedAndOnlyTheyCanChangeOrRemoveThem()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var alice = host.Store<INewsPublisherEntries>(await host.OpenAsync("alice"));
        var bob = host.Store<INewsPublisherEntries>(await host.OpenAsync("bob"));
        var entry = new NewsPublisherEntry("custom-one", "Custom News", Origin, Origin + "/login", ["https://id.example.test"]);

        // Act
        var added = await alice.AddAsync(entry, default);
        var duplicate = await alice.AddAsync(entry with { Id = "custom-two" }, default);
        var bobsOwn = await bob.AddAsync(entry with { Id = "bob-one" }, default);
        var updatedByBob = await bob.UpdateAsync(entry with { Name = "Renamed" }, default);
        var removedByBob = await bob.RemoveAsync(entry.Id, default);
        var second = await alice.AddAsync(new("custom-two", "Second", Second, Second + "/login", []), default);
        var taken = await alice.UpdateAsync(entry with { Origin = Second }, default);
        var moved = await alice.UpdateAsync(entry with { Origin = Moved, SignInUrl = Moved + "/login" }, default);
        var filled = new List<NewsPublisherChange>();
        for (var i = 3; i <= MaxPublishers; i++)
        {
            filled.Add(await alice.AddAsync(
                new($"custom-{i}", $"Publisher {i}", $"https://p{i}.example.test", $"https://p{i}.example.test/login", []), default));
        }
        var extra = await alice.AddAsync(
            new("custom-extra", "Extra", "https://extra.example.test", "https://extra.example.test/login", []), default);
        var (removed, removedAgain) = (await alice.RemoveAsync("custom-two", default), await alice.RemoveAsync("custom-two", default));

        // Assert
        Assert.Equal((NewsPublisherChange.Saved, NewsPublisherChange.DuplicateOrigin, NewsPublisherChange.Saved),
            (added, duplicate, bobsOwn));
        Assert.Equal((NewsPublisherChange.Missing, false), (updatedByBob, removedByBob));
        Assert.Equal((NewsPublisherChange.Saved, NewsPublisherChange.DuplicateOrigin, NewsPublisherChange.Saved),
            (second, taken, moved));
        Assert.All(filled, change => Assert.Equal(NewsPublisherChange.Saved, change));
        Assert.Equal(NewsPublisherChange.Limit, extra);
        Assert.Equal((true, false), (removed, removedAgain));
        var saved = await alice.ListAsync(default);
        Assert.Equal(MaxPublishers - 1, saved.Count);
        var custom = Assert.Single(saved, publisher => publisher.Id == entry.Id);
        Assert.Equal(("Custom News", Moved), (custom.Name, custom.Origin));
        Assert.Equal(entry.NavigationOrigins, custom.NavigationOrigins);
        Assert.Equal("bob-one", Assert.Single(await bob.ListAsync(default)).Id);
    }
}
