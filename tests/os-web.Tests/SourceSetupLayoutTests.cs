using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class SourceSetupLayoutTests
{
    [BrowserTheory]
    [InlineData(375)]
    [InlineData(1280)]
    public async Task SetupFieldsAndBackLinksAreReachableByKeyboard(int width)
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            ExecutablePath = BrowserTheoryAttribute.Executable,
            Headless = true,
        });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 850 } });
        var pages = new Dictionary<string, string>
        {
            ["/weather/setup"] = await RenderAsync<WeatherTab>(WeatherPaneView.Setup, new WeatherPaneView()),
            ["/news/setup"] = await RenderAsync<NewsTab>(NewsPaneView.Setup, new NewsPaneView()),
            ["/disabled/weather/setup"] = await RenderAsync<UnavailableSetupTab>(WeatherPaneView.Setup, new WeatherSetupUnavailableView()),
            ["/disabled/news/setup"] = await RenderAsync<UnavailableSetupTab>(NewsPaneView.Setup, new NewsSetupUnavailableView()),
        };
        await page.RouteAsync("https://setup.test/**", route =>
        {
            var path = new Uri(route.Request.Url).AbsolutePath;
            return pages.TryGetValue(path, out var html)
                ? route.FulfillAsync(new() { ContentType = "text/html", Body = html })
                : PaneLayoutPage.Serve(route, PaneLayoutPage.Html("<h1>Today</h1>"));
        });

        foreach (var (path, title, expectedLabel) in new[]
        {
            ("/weather/setup", "Add a weather place", "City or postal code"),
            ("/news/setup", "Follow news sources", "Feed URL"),
            ("/disabled/weather/setup", "Add a weather place", null),
            ("/disabled/news/setup", "Follow news sources", null),
        })
        {
            await page.GotoAsync($"https://setup.test{path}");
            Assert.True(await page.EvaluateAsync<int>("document.documentElement.scrollWidth") <= width, path);
            var heading = page.GetByRole(AriaRole.Heading, new() { Name = title, Level = 3, Exact = true });
            await heading.FocusAsync();
            await page.Keyboard.PressAsync("Tab");
            var back = page.GetByRole(AriaRole.Link, new() { Name = "Back to Today" });
            await Assertions.Expect(back).ToBeFocusedAsync();
            if (width == 375)
                Assert.True((await back.BoundingBoxAsync())?.Height >= 44);

            if (expectedLabel is not null)
            {
                await page.Keyboard.PressAsync("Tab");
                await Assertions.Expect(page.GetByLabel(expectedLabel, new() { Exact = true })).ToBeFocusedAsync();
                await page.Keyboard.PressAsync("Shift+Tab");
                await Assertions.Expect(back).ToBeFocusedAsync();
            }
            else
            {
                await Assertions.Expect(page.GetByText("This integration isn't enabled on this Taylor OS server.")).ToBeVisibleAsync();
                await Assertions.Expect(page.Locator("form")).ToHaveCountAsync(0);
            }

            await page.Keyboard.PressAsync("Enter");
            await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Today" })).ToBeVisibleAsync();
            await page.GoBackAsync();
            await Assertions.Expect(heading).ToBeVisibleAsync();
        }
    }

    private static async Task<string> RenderAsync<TPane>(PaneDestination destination, IPaneView view) where TPane : ControlPane
    {
        await using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.AddAuthorization().SetAuthorized("fixture")
            .SetClaims(new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()));
        ui.Services.AddLogging().AddSingleton(TimeProvider.System)
            .AddSingleton(new PaneRoutes([view]))
            .AddSingleton(Substitute.For<IWeatherPaneInputs>())
            .AddSingleton(Substitute.For<IAgentOrchestratorService>())
            .AddSingleton(Substitute.For<IPaneFailures>())
            .AddSingleton(Substitute.For<INewsSubscriptionStore>())
            .AddSingleton(Substitute.For<INewsCredentialSettings>())
            .AddSingleton(Substitute.For<INewsPublisherSettings>())
            .AddSingleton(Substitute.For<INewsDigestRuns>());
        var pane = ui.Render<CascadingValue<PaneNavigation>>(parameters => parameters
            .Add(cascade => cascade.Value, new PaneNavigation(destination, default))
            .AddChildContent<TPane>(child => child.Add(p => p.Title, view.Title).Add(p => p.Context, new([], null, default, default))));
        return PaneLayoutPage.Html($"<main style=\"padding: 0 30px; overflow-wrap: anywhere;\">{pane.Markup}</main>");
    }
}
