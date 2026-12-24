using Microsoft.Playwright;

namespace TayOs.Tests;

/// <summary>Serves bUnit-rendered pane markup to Chromium with the app's style sheets and the scoped pane styles.</summary>
internal static class PaneLayoutPage
{
    /// <summary>A page that links themes.css, app.css and panes.css around <paramref name="body"/>.</summary>
    public static string Html(string body) => $$"""
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><base href="/">
        <link rel="stylesheet" href="themes.css"><link rel="stylesheet" href="app.css"><link rel="stylesheet" href="panes.css">
        </head><body>{{body}}</body></html>
        """;

    public static Task Serve(IRoute route, string html)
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

    public static string Repository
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
}
