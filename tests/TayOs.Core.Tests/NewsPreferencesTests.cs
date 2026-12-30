using TayOs.Models;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class NewsPreferencesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(NewsPreferenceKind.Topic, "  Climate   Policy ", "climate policy")]
    [InlineData(NewsPreferenceKind.Topic, "---", null)]
    [InlineData(NewsPreferenceKind.Topic, "line\nbreak", null)]
    [InlineData(NewsPreferenceKind.Source, "WWW.Example.COM", "example.com")]
    [InlineData(NewsPreferenceKind.Source, "https://news.example.com/world?x=1", "news.example.com")]
    [InlineData(NewsPreferenceKind.Source, "example.com/world", null)]
    [InlineData(NewsPreferenceKind.Source, "https://user@example.com/", null)]
    [InlineData(NewsPreferenceKind.Source, "192.168.1.10", null)]
    [InlineData(NewsPreferenceKind.Source, "localhost", null)]
    public void NormalizesTopicsAndPublisherHosts(NewsPreferenceKind kind, string value, string? expected)
    {
        // Arrange

        // Act
        var normalized = NewsPreferences.Normalize(kind, value);

        // Assert
        Assert.Equal(expected, normalized);
    }

    [Fact]
    public void BoostsRankFirstAndMutedSourcesAreLeftOutWithReasons()
    {
        // Arrange
        var digest = Digest(
            Development("Markets rally on rate news.", ("a1", "one.example", 1), ("a2", "two.example", 2), ("a3", "three.example", 3)),
            Development("Local election results are in.", ("b1", "one.example", 1)),
            Development("Muted outlet reports a rumor.", ("c1", "blogs.muted.example", 0)),
            Development("Electioneering continues.", ("d1", "four.example", 0)));

        // Act
        var ranking = NewsPreferences.Rank(digest,
        [
            new(NewsPreferenceKind.Topic, "election", NewsPreferenceWeight.Boost),
            new(NewsPreferenceKind.Source, "muted.example", NewsPreferenceWeight.Mute),
            new(NewsPreferenceKind.Source, "two.example", NewsPreferenceWeight.Mute),
        ]);

        // Assert
        Assert.Equal(1, ranking.Hidden);
        Assert.Equal(["b1", "a1", "d1"], ranking.Developments.Select(item => item.Development.Sources[0].Id));
        var boosted = ranking.Developments[0];
        Assert.Equal(NewsPreferenceKind.Topic, Assert.Single(boosted.Boosts).Kind);
        // "Electioneering" doesn't match the whole word "election".
        Assert.Empty(ranking.Developments[2].Boosts);

        var trimmed = ranking.Developments[1];
        Assert.Equal("two.example", Assert.Single(trimmed.MutedSources).Value);
        Assert.Equal(["a1", "a3"], trimmed.Development.Sources.Select(source => source.Id));
        Assert.Equal(["a1", "a3"], trimmed.Development.Statements.SelectMany(statement => statement.ArticleIds));
        Assert.Equal((2, Now.AddHours(-1)), (trimmed.Development.SourceCount, trimmed.Development.LatestCoverageUtc));
    }

    [Theory]
    [InlineData(false, 0, new[] { "a1", "b1" })]
    [InlineData(true, 1, new[] { "a1" })]
    public void RankingKeepsDevelopmentOrderAndHidesMutedTopics(bool muteSports, int hidden, string[] visible)
    {
        // Arrange
        var digest = Digest(
            Development("Two outlets on transit funding.", ("a1", "one.example", 2), ("a2", "two.example", 3)),
            Development("Sports scores.", ("b1", "one.example", 1)));

        NewsPreference[] preferences = muteSports ? [new(NewsPreferenceKind.Topic, "sports", NewsPreferenceWeight.Mute)] : [];

        // Act
        var ranking = NewsPreferences.Rank(digest, preferences);

        // Assert
        Assert.Equal(hidden, ranking.Hidden);
        Assert.Equal(visible, ranking.Developments.Select(item => item.Development.Sources[0].Id));
    }

    private static NewsGroupedDigest Digest(params NewsDevelopment[] developments) =>
        new(Now.AddDays(-1), Now, "fixture", "v1", developments, false);

    private static NewsDevelopment Development(string text, params (string Id, string Publisher, int HoursAgo)[] sources) =>
        new([new(text, sources.Select(source => source.Id).ToArray())],
            sources.Select(source => new NewsDigestSource(source.Id, $"https://{source.Publisher}/{source.Id}", source.Publisher,
                false, "hash", Now.AddHours(-source.HoursAgo))).ToArray(),
            false, sources.Length, Now.AddHours(-sources.Min(source => source.HoursAgo)));
}
