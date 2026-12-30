using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using TayOs.Components.Panes;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class BrowserLocalePreferencesTests
{
    private const string DeviceModule = "./_content/TayOs.Panes/weather/device.js";

    [Theory]
    [InlineData("US", true)]
    [InlineData("pr", true)]
    [InlineData("GB", false)]
    [InlineData(null, false)]
    public async Task TheBrowserRegionDeterminesWhetherTheLocaleUsesCustomaryUnits(string? region, bool expected)
    {
        // Arrange
        await using var context = new BunitContext();
        context.Services.AddLogging().AddBrowserLocalePreferences();
        context.JSInterop.SetupModule(DeviceModule).Setup<string?>("getRegion").SetResult(region);
        var locale = context.Services.GetRequiredService<IBrowserLocalePreferences>();

        // Act
        var customary = await locale.UsesUsCustomaryUnitsAsync(default);

        // Assert
        Assert.Equal(expected, customary);
    }

    [Fact]
    public async Task WhenJavaScriptIsUnavailableTheBrowserDoesNotSuggestAUnitPreference()
    {
        // Arrange
        await using var context = new BunitContext();
        context.Services.AddLogging().AddBrowserLocalePreferences();
        context.JSInterop.SetupModule(DeviceModule).Setup<string?>("getRegion").SetException(new JSException("Unavailable"));
        var locale = context.Services.GetRequiredService<IBrowserLocalePreferences>();

        // Act
        var customary = await locale.UsesUsCustomaryUnitsAsync(default);

        // Assert
        Assert.Null(customary);
    }
}
