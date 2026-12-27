using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes.Traffic;
using TayOs.Services;
using TayOs.Traffic;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class TrafficPaneSourceTests
{
    private static readonly IntegrationProvider Provider = new("catalog", "Camera catalog");

    [Fact]
    public async Task UntilTheOwnerEnablesTheProviderTheCatalogIsNeverRead()
    {
        var (user, cameras, choices) = User();
        var catalog = Catalog();
        cameras.ListAsync(default).Returns([new SavedTrafficCamera(1, Provider.Id, "8205", "Summit")]);

        var data = await Inputs(user, catalog).ReadAsync(default);

        Assert.Equal(new TrafficSettingsData("Camera catalog", false, data.Cameras), data);
        Assert.Equal(new TrafficCameraRow(1, "8205", "Summit", false), Assert.Single(data.Cameras));
        await choices.Received(1).IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>());
        Assert.DoesNotContain(catalog.ReceivedCalls(), call => call.GetMethodInfo().Name is "SearchAsync" or "FindAsync");
    }

    [Fact]
    public async Task OnlyCamerasTheEnabledCatalogNoLongerListsAreMarked()
    {
        var (user, cameras, choices) = User();
        choices.IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        var catalog = Catalog();
        catalog.FindAsync(user, "8205", Arg.Any<CancellationToken>()).Returns(new TrafficCameraListing("8205", "Summit (renamed)"));
        cameras.ListAsync(default).Returns([
            new SavedTrafficCamera(1, Provider.Id, "8205", "Summit"),
            new SavedTrafficCamera(2, Provider.Id, "1234", "Retired"),
            new SavedTrafficCamera(3, "other", "1234", "Elsewhere"),
        ]);

        var data = await Inputs(user, catalog).ReadAsync(default);

        Assert.True(data.Enabled);
        Assert.Equal([new(1, "8205", "Summit", false), new(2, "1234", "Retired", true), new(3, null, "Elsewhere", false)], data.Cameras);
    }

    [Fact]
    public async Task AnUnavailableCatalogMarksNothingAndAddsUseTheCatalogsSource()
    {
        var (user, cameras, choices) = User();
        choices.IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        var catalog = Catalog();
        catalog.FindAsync(user, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<TrafficCameraListing?>(_ => throw new TrafficCatalogUnavailableException());
        cameras.ListAsync(default).Returns([new SavedTrafficCamera(1, Provider.Id, "8205", "Summit")]);
        var inputs = Inputs(user, catalog);

        Assert.False(Assert.Single((await inputs.ReadAsync(default)).Cameras).NoLongerListed);

        var camera = new TrafficCameraListing("9000", "Bridge");
        cameras.AddAsync(Provider.Id, camera, default).Returns(AddTrafficCameraResult.Added);
        Assert.Equal(AddTrafficCameraResult.Added, await inputs.AddAsync(camera, default));
    }

    [Fact]
    public async Task WithoutACatalogTheTabIsOffAndSearchIsUnavailable()
    {
        var (user, cameras, _) = User();
        cameras.ListAsync(default).Returns([]);
        var inputs = Inputs(user, null);

        var data = await inputs.ReadAsync(default);
        Assert.Equal((null, false), (data.ProviderName, data.Enabled));
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => inputs.SearchAsync("I-90", default));
    }

    private static ITrafficCameraCatalog Catalog()
    {
        var catalog = Substitute.For<ITrafficCameraCatalog>();
        catalog.Provider.Returns(Provider);
        return catalog;
    }

    private static ITrafficSettingsInputs Inputs(ITayOsUser user, ITrafficCameraCatalog? catalog)
    {
        var services = new ServiceCollection();
        if (catalog is not null)
            services.AddSingleton(catalog);
        TrafficPaneSource.Attach(user, services.BuildServiceProvider());
        return user.Features.GetRequiredFeature<ITrafficSettingsInputs>();
    }

    private static (ITayOsUser User, ITrafficCameras Cameras, IUserProviders Choices) User()
    {
        var user = Substitute.For<ITayOsUser>();
        var features = new FeatureCollection();
        user.Features.Returns(features);
        var cameras = Substitute.For<ITrafficCameras>();
        var choices = Substitute.For<IUserProviders>();
        features.Set(cameras);
        features.Set(choices);
        return (user, cameras, choices);
    }
}
