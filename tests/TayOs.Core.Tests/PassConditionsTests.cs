using Microsoft.AspNetCore.Http.Features;
using TayOs.Mountains;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class PassConditionsTests
{
    [Fact]
    public async Task MergesProvidersInDistanceOrderAndCapsTheCombinedResult()
    {
        var features = new FeatureCollection();
        features.AddPassConditions(new Feed(new([Pass("first", 2), Pass("first", 4), Pass("first", 6)])));
        features.AddPassConditions(new Feed(new([Pass("second", 1), Pass("second", 3), Pass("second", 5)])));

        var report = await features.Get<IPassConditionsFeature>()!.ReadAsync(default);

        Assert.Equal([1, 2, 3], report!.Passes.Select(pass => pass.Distance));
        Assert.Equal(["second", "first", "second"], report.Passes.Select(pass => pass.Credit.Name));
    }

    [Fact]
    public async Task MergesSetupServicesWithoutDuplicateLinks()
    {
        var features = new FeatureCollection();
        features.AddPassConditions(new Feed(new([]) { SetupServiceIds = ["first"] }));
        features.AddPassConditions(new Feed(new([]) { SetupServiceIds = ["first", "second"] }));

        var report = await features.Get<IPassConditionsFeature>()!.ReadAsync(default);

        Assert.Equal(["first", "second"], report!.SetupServiceIds);
    }

    [Fact]
    public async Task OneUnavailableSourceDoesNotDiscardTheOtherSourcesReports()
    {
        var features = new FeatureCollection();
        features.AddPassConditions(new Feed(null));
        var pass = Pass("available", 2);
        features.AddPassConditions(new Feed(new([pass])));

        Assert.Equal(pass, Assert.Single((await features.Get<IPassConditionsFeature>()!.ReadAsync(default))!.Passes));
    }

    private static MountainPassCondition Pass(string source, double distance) =>
        new("Pass", distance, null, null, [], null, DateTimeOffset.UnixEpoch, new("https://roads.example.test/pass"), new(source));

    private sealed class Feed(PassConditionsReport? report) : IPassConditionsFeature
    {
        public Task<PassConditionsReport?> ReadAsync(CancellationToken ct) => Task.FromResult(report);
    }
}
