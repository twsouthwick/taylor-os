using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Playwright;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// Lays out the Weather overview map in Chromium with the app's styles, with nearby places clustered and the cluster
/// expanded, and checks that pins, labels and the cluster's places stay separate and inside the map at each width.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class WeatherOverviewLayoutTests : IAsyncLifetime
{
    private static readonly (long Id, string City, string? Region, string Country, double Latitude, double Longitude, string Label,
        string Temperature, AlertSeverity? Alert)[] Places =
    [
        (1, "Vancouver", "BC", "Canada", 49.28, -123.12, "Pacific", "4 °C", AlertSeverity.Severe),
        (2, "Seattle", "WA", "United States", 47.61, -122.33, "Sound", "6 °C", null),
        (3, "Portland", "OR", "United States", 45.52, -122.68, "Rose", "8 °C", null),
        (4, "Lisbon", null, "Portugal", 38.72, -9.14, "Atlantic", "15 °C", null),
        (5, "Baku", null, "Azerbaijan", 40.41, 49.87, "Caspian", "11 °C", null),
        (6, "Cape Town", null, "South Africa", -33.92, 18.42, "Cape", "22 °C", null),
        (7, "Singapore", null, "Singapore", 1.35, 103.82, "Equator", "30 °C", null),
    ];

    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public async Task InitializeAsync()
    {
        if (BrowserTheoryAttribute.Executable is not { } executable)
            return;
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new() { ExecutablePath = executable, Headless = true });
    }

    public async Task DisposeAsync()
    {
        if (_browser is not null)
            await _browser.DisposeAsync();
        _playwright?.Dispose();
    }

    [BrowserTheory]
    [InlineData(375)]
    [InlineData(768)]
    [InlineData(1280)]
    [InlineData(1920)]
    public async Task NearbyPlacesShareAnExpandableClusterAndNoPinsOrLabelsOverlap(int width)
    {
        var html = await RenderAsync();
        var page = await _browser!.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 1000 } });
        await page.RouteAsync("https://weather.test/**", route => Serve(route, html));
        await page.GotoAsync("https://weather.test/");
        await page.WaitForFunctionAsync("""
            () => [...document.querySelectorAll('.weather-overview__outline')].every(img => img.complete && img.naturalWidth > 0)
            """);

        var layout = (await page.EvaluateAsync<JsonElement>(Measure)).Deserialize<Layout>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.True(layout.PageWidth <= width, $"The page is {layout.PageWidth} px wide at {width} px.");
        Assert.Equal(5, layout.Pins.Length);
        var cluster = Assert.Single(layout.Pins, pin => pin.Name.StartsWith("3 places nearby", StringComparison.Ordinal));
        Assert.Equal("3 places nearby: Pacific, Sound, Rose, Severe alert", cluster.Name);
        foreach (var pin in layout.Pins)
        {
            Assert.True(Inside(pin.Hit, layout.Map), $"{pin.Name} is outside the map at {width} px.");
            Assert.True(Inside(pin.Label, layout.Map), $"{pin.Name}'s label is outside the map at {width} px.");
        }
        foreach (var (a, b) in Pairs(layout.Pins))
        {
            Assert.False(Overlap(a.Hit, b.Hit), $"{a.Name} and {b.Name} overlap at {width} px.");
            Assert.False(Overlap(a.Label, b.Label), $"{a.Name} and {b.Name} labels overlap at {width} px.");
            Assert.False(Overlap(a.Label, b.Dot) || Overlap(b.Label, a.Dot), $"{a.Name} and {b.Name} cover each other at {width} px.");
        }

        Assert.Equal(["Pacific", "Sound", "Rose"], layout.ClusterPlaces.Select(place => place.Name));
        Assert.All(layout.ClusterPlaces, place =>
        {
            Assert.True(place.Box.Top >= layout.Map.Bottom, $"{place.Name} isn't listed below the map at {width} px.");
            Assert.True(place.Box.Right <= width && place.Box.Height >= 24, $"{place.Name} can't be selected at {width} px.");
        });
        foreach (var (a, b) in Pairs(layout.ClusterPlaces))
            Assert.False(Overlap(a.Box, b.Box), $"{a.Name} and {b.Name} overlap in the cluster list at {width} px.");
    }

    private const string Measure = """
        () => {
            const box = element => { const r = element.getBoundingClientRect(); return { left: r.left, top: r.top, right: r.right, bottom: r.bottom }; };
            const map = document.querySelector('.weather-overview__map');
            return {
                pageWidth: document.documentElement.scrollWidth,
                map: box(map),
                pins: [...map.querySelectorAll('.weather-overview__pin')].map(pin => ({
                    name: pin.getAttribute('aria-label'),
                    hit: box(pin),
                    dot: box(pin.querySelector('.weather-overview__dot')),
                    label: box(pin.querySelector('.weather-overview__label') ?? pin.querySelector('.weather-overview__dot')),
                })),
                clusterPlaces: [...document.querySelectorAll('.weather-overview__cluster-place')].map(place => ({
                    name: place.querySelector('strong').textContent.trim(),
                    box: box(place),
                })),
            };
        }
        """;

    private static async Task<string> RenderAsync()
    {
        await using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var places = Places.Select(place => new WeatherOverviewPlace(
            new(place.Id, place.City, place.Region, place.Country, place.Latitude, place.Longitude), place.Label,
            $"{place.Label} ({place.City})", place.Temperature, false, place.Alert, null)).ToArray();
        var overview = ui.Render<WeatherOverview>(parameters => parameters
            .Add(p => p.Context, new PaneViewContext([], null, default, default))
            .Add(p => p.Model, new WeatherOverviewControl(places, EventCallback<long>.Empty)));
        await overview.Find(".weather-overview__pin--cluster").ClickAsync(new());
        // The 30 px inset matches the dashboard shell around a pane card on a phone.
        return $$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><base href="/">
            <link rel="stylesheet" href="themes.css"><link rel="stylesheet" href="app.css"><link rel="stylesheet" href="panes.css">
            </head><body><main style="padding: 0 30px">{{overview.Markup}}</main></body></html>
            """;
    }

    private static Task Serve(IRoute route, string html)
    {
        var path = new Uri(route.Request.Url).AbsolutePath;
        if (path == "/")
            return route.FulfillAsync(new() { ContentType = "text/html", Body = html });
        var file = path switch
        {
            "/app.css" or "/themes.css" => Path.Combine(Repository, "src", "os-web", "wwwroot", path[1..]),
            "/panes.css" => ScopedStyles(),
            _ when path.StartsWith("/_content/TayOs.Panes/", StringComparison.Ordinal)
                => Path.Combine(Repository, "src", "TayOs.Panes", "wwwroot", path["/_content/TayOs.Panes/".Length..]),
            _ => null
        };
        if (file is null || !File.Exists(file))
            return route.FulfillAsync(new() { Status = 404 });
        return route.FulfillAsync(new()
        {
            ContentType = file.EndsWith(".svg", StringComparison.Ordinal) ? "image/svg+xml" : "text/css",
            BodyBytes = File.ReadAllBytes(file)
        });
    }

    // The component styles the build scoped to TayOs.Panes, from whichever configuration was built last.
    private static string? ScopedStyles() => new DirectoryInfo(Path.Combine(Repository, "artifacts", "obj", "TayOs.Panes"))
        .EnumerateFiles("TayOs.Panes.bundle.scp.css", SearchOption.AllDirectories)
        .OrderByDescending(file => file.LastWriteTimeUtc)
        .FirstOrDefault()?.FullName;

    private static string Repository
    {
        get
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "taylor-os.slnx")))
                    return directory.FullName;
            }
            throw new InvalidOperationException("The repository root was not found.");
        }
    }

    private static IEnumerable<(T, T)> Pairs<T>(T[] items) =>
        items.SelectMany((a, i) => items.Skip(i + 1).Select(b => (a, b)));

    private static bool Overlap(Box a, Box b) => a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    private static bool Inside(Box inner, Box outer) =>
        inner.Left >= outer.Left - 0.5 && inner.Right <= outer.Right + 0.5 && inner.Top >= outer.Top - 0.5 && inner.Bottom <= outer.Bottom + 0.5;

    private sealed record Box(double Left, double Top, double Right, double Bottom)
    {
        public double Height => Bottom - Top;
    }

    private sealed record Pin(string Name, Box Hit, Box Dot, Box Label);

    private sealed record ClusterPlace(string Name, Box Box);

    private sealed record Layout(double PageWidth, Box Map, Pin[] Pins, ClusterPlace[] ClusterPlaces);
}
