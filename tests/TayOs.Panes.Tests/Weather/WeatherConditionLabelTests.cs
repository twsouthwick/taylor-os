using Bunit;
using TayOs.Components.Panes.Weather;
using TayOs.Weather;
using Xunit;

namespace TayOs.Panes.Tests.Weather;

[Trait("Category", "Unit")]
public sealed class WeatherConditionLabelTests
{
    [Theory]
    [InlineData(WeatherCondition.Rain, true, "Rain")]
    [InlineData(WeatherCondition.Clear, true, "Clear")]
    [InlineData(WeatherCondition.Clear, false, "Clear night")]
    [InlineData(WeatherCondition.Unknown, null, "Unknown condition")]
    [InlineData(null, null, "Condition unavailable")]
    public async Task RendersAnAccessibleLabelWithADecorativeLocalIcon(WeatherCondition? condition, bool? isDay, string label)
    {
        // Arrange
        await using var context = new BunitContext();

        // Act
        var rendered = context.Render<WeatherConditionLabel>(parameters =>
            parameters.Add(c => c.Condition, condition).Add(c => c.IsDay, isDay));

        // Assert
        Assert.Equal(label, rendered.Find(".weather-condition > span").TextContent);
        var icon = rendered.Find("svg");
        Assert.Equal("true", icon.GetAttribute("aria-hidden"));
        Assert.Equal("false", icon.GetAttribute("focusable"));
        Assert.NotEmpty(rendered.Find("svg > path").GetAttribute("d")!);
    }
}
