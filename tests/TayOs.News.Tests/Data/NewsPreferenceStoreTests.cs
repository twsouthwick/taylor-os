using TayOs.Models;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class NewsPreferenceStoreTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task PreferencesAreNormalizedCappedAndResetForTheirOwnerOnly()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var alice = await host.OpenAsync("alice");
        var bob = await host.OpenAsync("bob");
        var preferences = alice.News.Preferences;
        Assert.True(await bob.News.Preferences.SetAsync(NewsPreferenceKind.Topic, "sports", NewsPreferenceWeight.Mute, default));
        for (var index = 0; index < NewsPreferences.MaxPreferences - 2; index++)
        {
            Assert.True(await preferences.SetAsync(NewsPreferenceKind.Topic, $"topic {index}", NewsPreferenceWeight.Boost, default));
        }

        // Act
        var normalized = await preferences.SetAsync(NewsPreferenceKind.Topic, " Climate  Policy ", NewsPreferenceWeight.Boost, default);
        var source = await preferences.SetAsync(NewsPreferenceKind.Source, "https://www.Example.test/world", NewsPreferenceWeight.Boost, default);
        var sameSource = await preferences.SetAsync(NewsPreferenceKind.Source, "example.test", NewsPreferenceWeight.Mute, default);
        var notAHost = await Record.ExceptionAsync(() =>
            preferences.SetAsync(NewsPreferenceKind.Source, "not a host", NewsPreferenceWeight.Mute, default));
        var overCap = await preferences.SetAsync(NewsPreferenceKind.Topic, "one too many", NewsPreferenceWeight.Boost, default);
        var changed = await preferences.SetAsync(NewsPreferenceKind.Topic, "topic 0", NewsPreferenceWeight.Mute, default);
        var cleared = await preferences.SetAsync(NewsPreferenceKind.Topic, "topic 1", null, default);
        var saved = await preferences.ListAsync(default);
        await preferences.ResetAsync(default);

        // Assert
        Assert.Equal((true, true, true, false, true, true), (normalized, source, sameSource, overCap, changed, cleared));
        Assert.IsAssignableFrom<ArgumentException>(notAHost);
        Assert.Equal(NewsPreferences.MaxPreferences - 1, saved.Count);
        Assert.Contains(new NewsPreference(NewsPreferenceKind.Topic, "climate policy", NewsPreferenceWeight.Boost), saved);
        Assert.Equal(new NewsPreference(NewsPreferenceKind.Source, "example.test", NewsPreferenceWeight.Mute),
            Assert.Single(saved, preference => preference.Kind == NewsPreferenceKind.Source));
        Assert.Contains(new NewsPreference(NewsPreferenceKind.Topic, "topic 0", NewsPreferenceWeight.Mute), saved);
        Assert.DoesNotContain(saved, preference => preference.Value is "topic 1" or "one too many");
        Assert.Empty(await preferences.ListAsync(default));
        Assert.Equal([new NewsPreference(NewsPreferenceKind.Topic, "sports", NewsPreferenceWeight.Mute)],
            await bob.News.Preferences.ListAsync(default));
    }
}
