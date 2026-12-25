using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class NewsPublisherStoreTests(PostgresFixture postgres)
{
    private const string Origin = "https://custom.example.test";

    [PostgresFact]
    public async Task PublishersAreOwnerScoped()
    {
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var contexts = new OwnerContexts(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        NewsPublisherStore store(Guid owner) => new(contexts.User(owner).Data, time);
        var entry = new NewsPublisherEntry("custom-one", "Custom News", Origin, Origin + "/login", ["https://id.example.test"]);

        Assert.Equal(NewsPublisherChange.Saved, await store(alice).AddAsync(entry, default));
        Assert.Equal(NewsPublisherChange.DuplicateOrigin, await store(alice).AddAsync(entry with { Id = "custom-two" }, default));
        Assert.Equal(NewsPublisherChange.Saved, await store(bob).AddAsync(entry, default));
        Assert.Equal(entry.NavigationOrigins, Assert.Single(await store(alice).ListAsync(default)).NavigationOrigins);

        // Another owner can't edit or remove it.
        Assert.Equal(NewsPublisherChange.Saved, await store(alice).UpdateAsync(entry with { Name = "Renamed" }, default));
        Assert.Equal(NewsPublisherChange.Missing, await store(bob).UpdateAsync(entry with { Id = "custom-two" }, default));
        Assert.False(await store(bob).RemoveAsync("custom-two", default));

        Assert.True(await store(alice).RemoveAsync(entry.Id, default));

        Assert.Empty(await store(alice).ListAsync(default));
        Assert.False(await store(alice).RemoveAsync(entry.Id, default));
        Assert.Equal("Custom News", Assert.Single(await store(bob).ListAsync(default)).Name);
    }

    [PostgresFact]
    public async Task APublisherCanMoveToAnUnusedOriginAndTheListIsCapped()
    {
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var alice = await new AppUserStore(factory, new FakeTimeProvider()).ResolveAsync("https://login.example.test", "alice", null, default);
        var contexts = new OwnerContexts(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        NewsPublisherStore store(Guid owner) => new(contexts.User(owner).Data, time);
        var entry = new NewsPublisherEntry("custom-one", "Custom News", Origin, Origin + "/login", []);
        Assert.Equal(NewsPublisherChange.Saved, await store(alice).AddAsync(entry, default));
        Assert.Equal(NewsPublisherChange.Saved, await store(alice).AddAsync(
            new("custom-two", "Second", "https://second.example.test", "https://second.example.test/login", []), default));

        Assert.Equal(NewsPublisherChange.DuplicateOrigin,
            await store(alice).UpdateAsync(entry with { Origin = "https://second.example.test" }, default));
        const string moved = "https://moved.example.test";
        Assert.Equal(NewsPublisherChange.Saved,
            await store(alice).UpdateAsync(entry with { Origin = moved, SignInUrl = moved + "/login" }, default));
        Assert.Contains(await store(alice).ListAsync(default), publisher => publisher.Origin == moved);

        for (var i = 3; i <= NewsPublisherStore.MaxPublishers; i++)
        {
            Assert.Equal(NewsPublisherChange.Saved, await store(alice).AddAsync(
                new($"custom-{i}", $"Publisher {i}", $"https://p{i}.example.test", $"https://p{i}.example.test/login", []), default));
        }
        Assert.Equal(NewsPublisherChange.Limit, await store(alice).AddAsync(
            new("custom-extra", "Extra", "https://extra.example.test", "https://extra.example.test/login", []), default));
    }
}
