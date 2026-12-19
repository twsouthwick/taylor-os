using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class NewsPreferenceStoreTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task PreferencesAreNormalizedOwnerScopedCappedAndReset()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var store = new NewsPreferenceStore(new OwnerScopedDbContextFactory(factory), new FakeTimeProvider());

        Assert.True(await store.SetAsync(alice, NewsPreferenceKind.Topic, " Climate  Policy ", NewsPreferenceWeight.Boost, default));
        Assert.True(await store.SetAsync(alice, NewsPreferenceKind.Source, "https://www.Example.test/world", NewsPreferenceWeight.Boost, default));
        Assert.True(await store.SetAsync(alice, NewsPreferenceKind.Source, "example.test", NewsPreferenceWeight.Mute, default));
        Assert.True(await store.SetAsync(bob, NewsPreferenceKind.Topic, "sports", NewsPreferenceWeight.Mute, default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SetAsync(alice, NewsPreferenceKind.Source, "not a host", NewsPreferenceWeight.Mute, default));

        Assert.Equal(
        [
            new NewsPreference(NewsPreferenceKind.Topic, "climate policy", NewsPreferenceWeight.Boost),
            new NewsPreference(NewsPreferenceKind.Source, "example.test", NewsPreferenceWeight.Mute),
        ], await store.ListAsync(alice, default));
        Assert.Equal([new NewsPreference(NewsPreferenceKind.Topic, "sports", NewsPreferenceWeight.Mute)],
            await store.ListAsync(bob, default));

        for (var index = 2; index < NewsPreferences.MaxPreferences; index++)
        {
            Assert.True(await store.SetAsync(alice, NewsPreferenceKind.Topic, $"topic {index}", NewsPreferenceWeight.Boost, default));
        }
        Assert.False(await store.SetAsync(alice, NewsPreferenceKind.Topic, "one too many", NewsPreferenceWeight.Boost, default));
        Assert.True(await store.SetAsync(alice, NewsPreferenceKind.Topic, "climate policy", NewsPreferenceWeight.Mute, default));
        Assert.True(await store.SetAsync(alice, NewsPreferenceKind.Topic, "climate policy", null, default));
        Assert.Equal(NewsPreferences.MaxPreferences - 1, (await store.ListAsync(alice, default)).Count);

        Assert.Equal(NewsPreferences.MaxPreferences - 1, await store.ResetAsync(alice, default));
        Assert.Empty(await store.ListAsync(alice, default));
        Assert.Single(await store.ListAsync(bob, default));
    }
}
