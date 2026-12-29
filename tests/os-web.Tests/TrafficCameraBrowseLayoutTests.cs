using Bunit;
using Microsoft.Playwright;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Traffic;
using TayOs.Traffic;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace TayOs.Tests;

[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class TrafficCameraBrowseLayoutTests
{
    [BrowserTheory]
    [InlineData(390, "material")]
    [InlineData(1280, "material")]
    [InlineData(390, "fluent")]
    [InlineData(1280, "fluent")]
    [InlineData(390, "cupertino")]
    [InlineData(1280, "cupertino")]
    public async Task CameraCaptionAndCreditsStayReadableWhenTheSnapshotIsUnavailable(int width, string design)
    {
        await using var ui = new BunitContext();
        var camera = new TrafficCameraSnapshot(1, "Summit East", TrafficSnapshot.Unavailable with
        {
            Caption = "Looking east <toward the summit>",
            AdditionalCredit = "Image by <fixture partner>",
        })
        {
            SourceName = "Fixture cams",
            Credit = new("Images courtesy of Fixture cams", new("https://fixture.example/"))
            {
                LicenseLink = new("https://fixture.example/license"),
            },
        };
        var card = ui.Render<TrafficSnapshotCard>(parameters => parameters
            .Add(component => component.Model, new TrafficSnapshotControl(camera, DateTimeOffset.UnixEpoch)));
        var html = PaneLayoutPage.Html($"""<main style="padding: 0 30px">{card.Markup}</main>""", design: design);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 850 } });
        await page.RouteAsync("https://traffic.test/**", route => PaneLayoutPage.Serve(route, html));
        await page.GotoAsync("https://traffic.test/");

        await Expect(page.GetByText("Snapshot unavailable")).ToBeVisibleAsync();
        await Expect(page.GetByText("Looking east <toward the summit>")).ToBeVisibleAsync();
        await Expect(page.GetByText("Image by <fixture partner>")).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Link, new() { Name = "Images courtesy of Fixture cams" })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Link, new() { Name = "License" })).ToHaveAttributeAsync("href", "https://fixture.example/license");
        await Expect(page.Locator(".traffic-camera img")).ToHaveCountAsync(0);
        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth"));
    }

    [BrowserTheory]
    [InlineData(390, "material")]
    [InlineData(1280, "material")]
    [InlineData(390, "fluent")]
    [InlineData(1280, "fluent")]
    [InlineData(390, "cupertino")]
    [InlineData(1280, "cupertino")]
    public async Task BrowseControlsAndCameraActionsFitWithoutHorizontalScrolling(int width, string design)
    {
        await using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var group = new TrafficCameraGroup("idaho-511:i-84", "I-84 · Idaho 511", 2);
        var otherGroup = new TrafficCameraGroup("udot-traffic:i-84", "I-84 · UDOT Traffic", 1);
        var picker = ui.Render<TrafficCameraBrowse>(parameters => parameters
            .Add(component => component.Model, new TrafficBrowseControl(true, false, [group, otherGroup], group.Id, default, default)));
        var list = ui.Render<TrafficCameraGroupList>(parameters => parameters
            .Add(component => component.Model, new TrafficGroupControl(group,
                [new("1", "I-84 at the Boise interchange - Looking west from the approach to the westbound collector-distributor lane"),
                    new("2", "I-84 at Milepost 52")],
                camera => new PaneButton(camera.CameraId == "1" ? "Add" : "Saved", default)
                    { Disabled = camera.CameraId == "2" }) { SourceName = _ => "Idaho 511" }));
        var html = PaneLayoutPage.Html($"""<main style="padding: 0 30px">{picker.Markup}{list.Markup}</main>""", design: design);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 850 } });
        await page.RouteAsync("https://traffic.test/**", route => PaneLayoutPage.Serve(route, html));
        await page.GotoAsync("https://traffic.test/");

        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Browse by route" })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Combobox, new() { Name = "Camera group" })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Option, new() { Name = "I-84 · UDOT Traffic" })).ToBeAttachedAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Add", Exact = true })).ToBeEnabledAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Saved", Exact = true })).ToBeDisabledAsync();
        await Expect(page.Locator(".traffic-group-row").GetByText("Idaho 511", new() { Exact = true }).First).ToBeVisibleAsync();
        if (Environment.GetEnvironmentVariable("TAYOS_LAYOUT_SCREENSHOTS") is { Length: > 0 } screenshots)
            await page.ScreenshotAsync(new() { Path = Path.Combine(screenshots, $"traffic-browse-{design}-{width}.png"), FullPage = true });
        Assert.True(await page.EvaluateAsync<bool>("""
            () => document.documentElement.scrollWidth <= innerWidth &&
                  [...document.querySelectorAll('.traffic-group-row')].every(row => {
                      const bounds = row.getBoundingClientRect();
                      const name = row.querySelector('strong').getBoundingClientRect();
                      const source = row.querySelector('small').getBoundingClientRect();
                      const action = row.querySelector('button').getBoundingClientRect();
                      return name.right <= action.left && source.right <= action.left && action.right <= bounds.right &&
                          name.top >= bounds.top && source.bottom <= bounds.bottom && name.bottom <= source.top;
                  })
            """));
    }
}
