using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Microsoft.Playwright;
using NSubstitute;
using TayOs.Components.Layout;
using TayOs.Components.Panes.Today;
using TayOs.Models;
using TayOs.Services;
using TayOs.Today;
using TayOs.Tests.Infrastructure;
using UglyToad.PdfPig;
using Xunit;
using static TayOs.Tests.TodayPaperTests;

namespace TayOs.Tests;

/// <summary>
/// Prints The Today Paper through a real Chromium print-to-PDF and checks the PDF itself: one US Legal page, the
/// required stories present, full messages either whole or clearly labeled as summaries, and nothing clipped.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class TodayPaperPrintTests(ChromiumFixture chromium) : IClassFixture<ChromiumFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    private const string Unbroken = "REF-7F3A9C2E1B4D8F6A0C5E9B3D7F1A4C8E2B6D0F9A3C7E1B5D9F2A6C0E4B8D3F7A1C5E9B";
    private const string OversizedEnd = "END-OF-THE-VERY-LONG-THREAD";
    private const string Forecast = "Home · High 54°F · Low 41°F · 40% chance of precipitation";

    [BrowserTheory]
    [InlineData("sparse", PaperLayout.FrontPage)]
    [InlineData("sparse", PaperLayout.DeskEdition)]
    [InlineData("typical", PaperLayout.FrontPage)]
    [InlineData("typical", PaperLayout.DeskEdition)]
    [InlineData("busy", PaperLayout.FrontPage)]
    [InlineData("busy", PaperLayout.DeskEdition)]
    [InlineData("oversized", PaperLayout.FrontPage)]
    [InlineData("oversized", PaperLayout.DeskEdition)]
    public async Task EachSampleFitsTheSheetByDroppingAndShorteningOnlyWhatItMust(string sample, PaperLayout layout)
    {
        // Arrange
        var edition = Sample(sample, layout);

        // Act
        await using var composed = await ComposeAsync(edition);

        // Assert
        var fit = composed.Fit;
        Assert.Equal("fits", fit.State);
        Assert.Null(fit.Reason);
        Assert.Equal(0, await composed.Page.EvaluateAsync<int>(ClippedRequiredElements));
        foreach (var id in fit.Dropped)
            Assert.Matches("^(mail|news)-", id);
        switch (sample)
        {
            case "sparse":
                Assert.Empty(fit.Dropped);
                Assert.Empty(fit.Summarized);
                Assert.Empty(fit.Details);
                break;
            case "typical":
                Assert.Empty(fit.Summarized);
                Assert.Empty(fit.Details);
                break;
            case "busy":
                // Optional stories go before any full message is shortened.
                Assert.NotEmpty(fit.Dropped);
                Assert.Empty(fit.Summarized);
                // Calendar names and locations go from the latest event first.
                var trimmed = fit.Details.Select(id => Assert.IsType<PaperAppointment>(PaperPrint.Find(edition, id)).Event.Start).ToArray();
                Assert.Equal(trimmed.OrderDescending(), trimmed);
                break;
            case "oversized":
                // Only the message that can't fit even alone is shortened; the other stays whole.
                Assert.Equal(["mail-0"], fit.Summarized);
                break;
        }
    }

    [BrowserTheory]
    [InlineData("sparse", PaperLayout.FrontPage)]
    [InlineData("sparse", PaperLayout.DeskEdition)]
    [InlineData("typical", PaperLayout.FrontPage)]
    [InlineData("typical", PaperLayout.DeskEdition)]
    [InlineData("busy", PaperLayout.FrontPage)]
    [InlineData("busy", PaperLayout.DeskEdition)]
    [InlineData("oversized", PaperLayout.FrontPage)]
    [InlineData("oversized", PaperLayout.DeskEdition)]
    public async Task PrintsEachSampleOnExactlyOneLegalPageWithoutClippingRequiredContent(string sample, PaperLayout layout)
    {
        // Arrange
        var edition = Sample(sample, layout);
        await using var composed = await ComposeAsync(edition);
        var (page, fit) = (composed.Page, composed.Fit);

        // Act
        var pdf = await PrintAsync(page, $"{sample}-{layout}");

        // Assert
        using var document = PdfDocument.Open(pdf);
        var sheet = Assert.Single(document.GetPages());
        Assert.Equal(612, sheet.Width, 0.5);
        Assert.Equal(1008, sheet.Height, 0.5);
        var all = Squash(string.Concat(sheet.GetWords().Select(word => word.Text)));
        Assert.Contains(Squash("The Today Paper"), all);
        Assert.DoesNotContain(Squash("Sign out"), all);
        Assert.DoesNotContain(Squash("Legal print preview"), all);
        Assert.DoesNotContain(Squash("Curate with Copilot"), all);
        Assert.DoesNotContain(Squash("Git revision:"), all);
        Assert.Equal(Squash(Forecast), Assert.Single(await PrintedAsync(page, sheet, ".print-masthead-text")));
        Assert.DoesNotContain(Squash("Weather data by"), all);
        Assert.DoesNotContain(Squash("CC BY"), all);

        // Required content is checked block by block against the words the PDF actually printed inside each block.
        if (edition.Lead is PaperCorrespondence lead)
            Assert.Equal(Squash(lead.Facts.Subject), Assert.Single(await PrintedAsync(page, sheet, "[data-fit-id='mail-0'] > h2")));
        Assert.Equal(edition.Sections.SelectMany(section => section.Content.Items).OfType<PaperAppointment>()
            .Select(item => Squash(item.Event.Title)), await PrintedAsync(page, sheet, ".print-appointment h3"));

        // Every nominated full message is either printed whole or labeled as a summary, never cut short. The second one
        // carries a long unbroken reference, which must wrap inside its column rather than run off the sheet.
        if (sample != "sparse")
            Assert.Contains(Squash(Unbroken), Assert.Single(await PrintedAsync(page, sheet, "[data-fit-id='mail-1'] .print-full-text")));
        foreach (var story in edition.Sections.SelectMany(section => section.Content.Items).OfType<PaperCorrespondence>())
        {
            if (story.FullText is not { State: PaperFullTextState.Loaded, Text: var body })
                continue;
            var id = PaperPrint.Id(edition, story);
            var block = $"[data-fit-id='{id}']";
            if (fit.Summarized.Contains(id))
            {
                Assert.Empty(await PrintedAsync(page, sheet, $"{block} .print-full-text"));
                var summary = Assert.Single(await PrintedAsync(page, sheet, $"{block} .print-variant-summary"));
                Assert.Contains(Squash("Not the full message"), summary);
                Assert.Contains(Squash("Not in full on this sheet. Read it in the web edition"), summary);
                Assert.DoesNotContain(Squash(OversizedEnd), all);
            }
            else
            {
                Assert.Equal(Squash(body), Assert.Single(await PrintedAsync(page, sheet, $"{block} .print-full-text")));
                Assert.Contains(Squash("Full message · Plain text"), Assert.Single(await PrintedAsync(page, sheet, $"{block} .print-variant-full")));
            }
        }

        foreach (var id in fit.Dropped)
            Assert.Empty(await PrintedAsync(page, sheet, $"[data-fit-id='{id}']"));
        var footer = Assert.Single(await PrintedAsync(page, sheet, ".print-footer"));
        Assert.Contains(Squash(fit.Dropped.Count + fit.Summarized.Count + fit.Details.Count == 0 ? "Complete edition" : "See the web edition"),
            footer, StringComparison.OrdinalIgnoreCase);
    }

    [BrowserTheory]
    [InlineData(PaperLayout.FrontPage)]
    [InlineData(PaperLayout.DeskEdition)]
    public async Task ExplainsWhyRequiredContentCannotFit(PaperLayout layout)
    {
        // Arrange
        var edition = Impossible(layout);

        // Act
        await using var composed = await ComposeAsync(edition);

        // Assert
        Assert.Equal("overflow", composed.Fit.State);
        Assert.Contains("don't fit on one Legal sheet", composed.Fit.Reason);
    }

    [BrowserTheory]
    [InlineData(PaperLayout.FrontPage)]
    [InlineData(PaperLayout.DeskEdition)]
    public async Task PrintsTheExplanationAndNoPartialEditionWhenRequiredContentCannotFit(PaperLayout layout)
    {
        // Arrange
        await using var composed = await ComposeAsync(Impossible(layout));

        // Act
        var pdf = await PrintAsync(composed.Page, $"impossible-{layout}");

        // Assert
        using var document = PdfDocument.Open(pdf);
        var sheet = Assert.Single(document.GetPages());
        var text = Squash(string.Concat(sheet.GetWords().Select(word => word.Text)));
        Assert.Contains(Squash("can't be printed on one US Legal sheet"), text);
        Assert.Contains(Squash("don't fit on one Legal sheet"), text);
        Assert.DoesNotContain(Squash("Required meeting 0"), text);
    }

    [BrowserTheory]
    [InlineData(375, PaperLayout.FrontPage, "material")]
    [InlineData(1280, PaperLayout.DeskEdition, "material")]
    [InlineData(375, PaperLayout.DeskEdition, "fluent")]
    [InlineData(1280, PaperLayout.FrontPage, "fluent")]
    [InlineData(375, PaperLayout.FrontPage, "cupertino")]
    [InlineData(1280, PaperLayout.DeskEdition, "cupertino")]
    public async Task ShowsBoundedTaskSectionOnScreen(int width, PaperLayout layout, string design)
    {
        // Arrange
        var edition = WithTasks(layout);

        // Act
        await using var composed = await ComposeAsync(edition, width, design);

        // Assert
        var page = composed.Page;
        Assert.Equal(PaperPrintFit.Fits, composed.Fit.State);
        Assert.Equal(0, await page.EvaluateAsync<int>(ClippedRequiredElements));
        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth"));
        Assert.True(await page.Locator(".paper-masthead").GetByText(Forecast, new() { Exact = true }).IsVisibleAsync());
        Assert.True(await page.GetByRole(AriaRole.Heading, new() { Name = "Tasks", Exact = true }).IsVisibleAsync());
        Assert.True(await page.Locator("article.paper").GetByText("Meeting 0: planning review", new() { Exact = true }).IsVisibleAsync());
        Assert.True(await page.GetByText("3 more", new() { Exact = true }).First.IsVisibleAsync());
        await page.ScreenshotAsync(new() { FullPage = true, Path = Path.Combine(Artifacts(), $"tasks-{design}-{width}-screen.png") });
    }

    [BrowserTheory]
    [InlineData(375, PaperLayout.FrontPage, "material")]
    [InlineData(1280, PaperLayout.DeskEdition, "material")]
    [InlineData(375, PaperLayout.DeskEdition, "fluent")]
    [InlineData(1280, PaperLayout.FrontPage, "fluent")]
    [InlineData(375, PaperLayout.FrontPage, "cupertino")]
    [InlineData(1280, PaperLayout.DeskEdition, "cupertino")]
    public async Task PrintsBoundedTaskSectionOnOneLegalSheet(int width, PaperLayout layout, string design)
    {
        // Arrange
        await using var composed = await ComposeAsync(WithTasks(layout), width, design);

        // Act
        var pdf = await PrintAsync(composed.Page, $"tasks-{design}-{width}");

        // Assert
        using var document = PdfDocument.Open(pdf);
        var text = Squash(string.Concat(Assert.Single(document.GetPages()).GetWords().Select(word => word.Text)));
        Assert.Contains(Squash(Forecast), text);
        Assert.Contains(Squash("Return the library books"), text);
        Assert.Contains(Squash("Studio · Print queue"), text);
        Assert.Contains(Squash("3 more"), text);
        Assert.Contains(Squash("Saved tasks are unavailable for some accounts."), text);
    }

    private static TodayPaperEdition Impossible(PaperLayout layout)
    {
        var sample = Sample("busy", layout);
        PaperEditionSection schedule = new(Schedule,
            new(Enumerable.Range(0, 70).Select(i => Appointment($"Required meeting {i}", Now.AddMinutes(i * 5))).ToArray(), []));
        return sample with
        {
            Sections = sample.Sections.Select(section => section.Descriptor == Schedule ? schedule : section).ToArray(),
        };
    }

    private static TodayPaperEdition WithTasks(PaperLayout layout)
    {
        var tasks = new PaperEditionSection(new("tasks", "Tasks", 40, KeepAll: true), new(
            [new PaperArticle("Return the library books", "Overdue (Dec 19) · Personal · Errands"),
             new PaperArticle("Approve the proofs", "Due today · Studio · Print queue"),
             new PaperArticle(new string('A', 80), $"Due today · {new string('B', 40)} · {new string('C', 40)}"),
             new PaperArticle("Pick up supplies", "Due today · Personal · Errands")],
            [new(PaperSourceState.Failed, "Saved tasks are unavailable for some accounts.")]) { MoreCount = 3 });
        var sample = Sample("typical", layout);
        return sample with { Sections = [.. sample.Sections, tasks] };
    }

    private async Task<Composed> ComposeAsync(TodayPaperEdition edition, int width = 1280, string design = "fluent")
    {
        var html = await RenderAsync(edition, design);
        var context = await chromium.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = 1000 } });
        var page = await context.NewPageAsync();
        await page.RouteAsync("**/*", route => new Uri(route.Request.Url).Host == "paper.test" ? Serve(route, html) : route.AbortAsync());
        await page.GotoAsync("https://paper.test/today/paper");
        var json = await page.EvaluateAsync<JsonElement>(
            "async () => (await import('/_content/TayOs.Panes/today-paper.js')).fit(document.querySelector('.paper-print'))");
        var fit = json.Deserialize<PaperPrintFit>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        return new(context, page, fit);
    }

    private sealed record Composed(IBrowserContext Context, IPage Page, PaperPrintFit Fit) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private static async Task<byte[]> PrintAsync(IPage page, string name)
    {
        var pdf = await page.PdfAsync(new() { PreferCSSPageSize = true, PrintBackground = true });
        var artifacts = Artifacts();
        await File.WriteAllBytesAsync(Path.Combine(artifacts, $"{name}.pdf"), pdf);

        // The on-screen preview is the same measured sheet the PDF came from.
        await page.EvaluateAsync("() => { document.querySelector('.paper-print').classList.add('paper-print--preview'); document.querySelector('.paper').hidden = true; }");
        await page.Locator(".paper-print-sheet").ScreenshotAsync(new() { Path = Path.Combine(artifacts, $"{name}-preview.png") });
        return pdf;
    }

    // The words the PDF printed inside each matching element's box, line by line.
    private static async Task<string[]> PrintedAsync(IPage page, UglyToad.PdfPig.Content.Page sheet, string selector)
    {
        var boxes = await page.EvaluateAsync<double[][]>("""
            selector => {
                const sheet = document.querySelector('.paper-print-sheet').getBoundingClientRect();
                return [...document.querySelectorAll('.paper-print-sheet ' + selector)].map(element => {
                    const box = element.getBoundingClientRect();
                    return [box.left - sheet.left, box.top - sheet.top, box.right - sheet.left, box.bottom - sheet.top];
                });
            }
            """, selector);
        const double PointsPerPixel = 0.75;
        var words = sheet.GetWords().ToArray();
        return boxes.Select(box => Squash(string.Concat(words
            .Where(word =>
            {
                var x = word.BoundingBox.Centroid.X / PointsPerPixel;
                var y = (sheet.Height - word.BoundingBox.Centroid.Y) / PointsPerPixel;
                return x >= box[0] && x <= box[2] && y >= box[1] && y <= box[3];
            })
            .OrderByDescending(word => Math.Round(word.Letters[0].StartBaseLine.Y))
            .ThenBy(word => word.BoundingBox.Left)
            .Select(word => word.Text)))).ToArray();
    }

    private static Task Serve(IRoute route, string html)
    {
        var path = new Uri(route.Request.Url).AbsolutePath;
        var file = path switch
        {
            "/app.css" or "/themes.css" or "/designs.css" => Path.Combine(Repository, "src", "os-web", "wwwroot", path[1..]),
            "/host-scoped.css" => ScopedStyles("os-web", "TayOs"),
            "/panes-scoped.css" => ScopedStyles("TayOs.Panes", "TayOs.Panes"),
            _ when path.StartsWith("/_content/TayOs.Panes/", StringComparison.Ordinal)
                => Path.Combine(Repository, "src", "TayOs.Panes", "wwwroot", path["/_content/TayOs.Panes/".Length..]),
            _ => null
        };
        if (path == "/today/paper")
            return route.FulfillAsync(new() { ContentType = "text/html", Body = html });
        if (file is null || !File.Exists(file))
            return route.FulfillAsync(new() { Status = 404 });
        return route.FulfillAsync(new()
        {
            ContentType = file.EndsWith(".js", StringComparison.Ordinal) ? "text/javascript" : "text/css",
            BodyBytes = File.ReadAllBytes(file)
        });
    }

    private static string ScopedStyles(string project, string assembly) => Path.Combine(Repository, "artifacts", "obj",
        project, new DirectoryInfo(AppContext.BaseDirectory).Name, "scopedcss", "projectbundle", $"{assembly}.bundle.scp.css");

    // Renders the real reader component inside the real app layout, so printing must hide the app chrome too.
    private static async Task<string> RenderAsync(TodayPaperEdition edition, string design)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddAuthorizationCore(options => options.AddPolicy(OwnerIdentity.Policy, policy => policy.RequireAuthenticatedUser()))
            .AddSingleton<AuthenticationStateProvider, AnonymousState>()
            .AddSingleton(Substitute.For<IJSRuntime>())
            .AddSingleton(new TayOs.Components.Panes.PaneRoutes([new TodayPaneView()]))
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var body = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            RenderFragment paper = builder =>
            {
                builder.OpenComponent<TodayPaper>(0);
                builder.AddComponentParameter(1, nameof(TodayPaper.Edition), edition);
                builder.CloseComponent();
            };
            RenderFragment layout = builder =>
            {
                builder.OpenComponent<LayoutView>(0);
                builder.AddComponentParameter(1, nameof(LayoutView.Layout), typeof(MainLayout));
                builder.AddComponentParameter(2, nameof(LayoutView.ChildContent), paper);
                builder.CloseComponent();
            };
            var output = await renderer.RenderComponentAsync<CascadingAuthenticationState>(
                ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(CascadingAuthenticationState.ChildContent)] = layout }));
            return output.ToHtmlString();
        });
        return $$"""
            <!DOCTYPE html>
            <html lang="en" data-design="{{design}}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><base href="/">
            <link rel="stylesheet" href="themes.css"><link rel="stylesheet" href="designs.css"><link rel="stylesheet" href="app.css">
            <link rel="stylesheet" href="panes-scoped.css"><link rel="stylesheet" href="host-scoped.css">
            </head><body>{{body}}</body></html>
            """;
    }

    private const string ClippedRequiredElements = """
        () => {
            let clipped = 0;
            for (const column of document.querySelectorAll('.paper-print-sheet .print-column')) {
                const box = column.getBoundingClientRect();
                if (column.scrollHeight > column.clientHeight + 1 || column.scrollWidth > column.clientWidth + 1) clipped++;
                for (const element of column.querySelectorAll('*')) {
                    const rect = element.getBoundingClientRect();
                    if (rect.width === 0 && rect.height === 0) continue;
                    if (rect.bottom > box.bottom + 1 || rect.right > box.right + 1) clipped++;
                }
            }
            return clipped;
        }
        """;

    private static TodayPaperEdition Sample(string sample, PaperLayout layout)
    {
        var curation = new PaperCuration(Now, "Proofs are due before the 9 AM handoff, and the studio closes early today.", layout);
        return (sample switch
        {
            "sparse" => new(Now, Pacific, null,
                [new(Schedule, new([Appointment("Dentist", Now.AddHours(1))], [])),
                 new(Inbox, new([Mail("Library hold ready", "Your hold is ready for pickup until Friday.")], [])),
                 new(Reports, new([], [new(PaperSourceState.Stale, "The saved News digest window ended at least a day ago.")]))], null)
            {
                Curation = curation
            },
            "typical" => Typical(curation, 4, 3, 5, body: Body(9)),
            "busy" => Typical(curation, 12, 8, 5, body: Body(6)),
            "oversized" => Typical(curation, 8, 5, 4, body: Body(400) + $"\n{OversizedEnd}"),
            _ => throw new ArgumentOutOfRangeException(nameof(sample))
        }) with { Masthead = [new(Forecast)] };
    }

    private static TodayPaperEdition Typical(PaperCuration curation, int events, int mail, int news, string body)
    {
        var lead = Mail("Review the proofs before the print run", "Confirm the proofs before the print run.") with
        {
            FullText = new(PaperFullTextState.Loaded, body)
        };
        var second = Mail("Contract wording for the venue", "The venue wants the cancellation clause confirmed.") with
        {
            FullText = new(PaperFullTextState.Loaded, $"Hi Taylor,\nCould you confirm clause 4.2 as written? Reference {Unbroken}.\nThanks, Jordan")
        };
        var items = new[] { lead, second }.Concat(Enumerable.Range(0, mail).Select(i =>
            Mail($"Needs you item {i}: follow up on the shared plan", $"Saved summary {i}: a short request that needs a reply this week, with enough words to wrap across a couple of lines in the rail."))).ToArray();
        var stories = Enumerable.Range(0, news).Select(i => new PaperReport(
            [new($"Feed story {i}: the city council approved later library hours for the winter season after a long public meeting.", [$"a{i}"]),
             new($"Supporting statement {i} with more context about the decision and what changes for residents next month.", [$"a{i}"])],
            [new($"a{i}", $"https://ledger.example.com/{i}", "Civic Ledger", i % 2 == 0)], false)).ToArray();
        var agenda = Enumerable.Range(0, events).Select(i => Appointment($"Meeting {i}: planning review", Now.AddMinutes(30 * i))).ToArray();
        return new(Now, Pacific, null,
            [new(Schedule, new(agenda, [])), new(Inbox, new(items, [])), new(Reports, new(stories, []))], lead) { Curation = curation };
    }

    private static string Body(int paragraphs) => string.Join("\n\n", Enumerable.Range(0, paragraphs).Select(i =>
        $"Paragraph {i}: the printer needs the final proofs by nine, so please check the captions, the page numbers and the credits on the inside spread before you sign off."));

    private static PaperCorrespondence Mail(string subject, string summary) =>
        new(new("office", "Office", subject, 1, "Sam Rivera", subject, Now.AddHours(-2), "https://mail.example.com/" + subject.Length), summary);

    private static PaperAppointment Appointment(string title, DateTimeOffset start) => new(new("office", "work", "Work"),
        new(title, null, title, start, start.AddMinutes(25), null, null, "busy", "accepted", false) { Location = "Room 4" });

    private static string Title(PaperStory story) => story switch
    {
        PaperCorrespondence mail => mail.Facts.Subject,
        PaperReport news => news.Statements[0].Text,
        PaperAppointment appointment => appointment.Event.Title,
        _ => ""
    };

    private static string Squash(string text) => Regex.Replace(text, @"\s+", "");

    private static string Artifacts()
    {
        var path = Environment.GetEnvironmentVariable("TAYOS_PRINT_ARTIFACTS") is { Length: > 0 } configured
            ? configured
            : Path.Combine(AppContext.BaseDirectory, "today-paper-print");
        Directory.CreateDirectory(path);
        return path;
    }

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

    private sealed class AnonymousState : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new System.Security.Claims.ClaimsPrincipal()));
    }
}

/// <summary>
/// Runs only where Chromium is available: TAYOS_CHROMIUM, an installed Chrome or Chromium, or a Playwright download.
/// In CI a missing browser fails the test instead of skipping it.
/// </summary>
public sealed class BrowserTheoryAttribute : TheoryAttribute
{
    public static readonly string? Executable = Find();

    public BrowserTheoryAttribute()
    {
        if (Executable is null && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")))
            Skip = "Chromium was not found. Set TAYOS_CHROMIUM to run the print tests.";
    }

    private static string? Find()
    {
        if (Environment.GetEnvironmentVariable("TAYOS_CHROMIUM") is { Length: > 0 } configured)
            return configured;
        string[] names = OperatingSystem.IsWindows() ? ["chrome.exe", "msedge.exe"] : ["google-chrome", "google-chrome-stable", "chromium", "chromium-browser"];
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                if (File.Exists(Path.Combine(directory, name)))
                    return Path.Combine(directory, name);
            }
        }
        var cache = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH") is { Length: > 0 } browsers
            ? browsers
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "ms-playwright");
        return Directory.Exists(cache)
            ? Directory.GetDirectories(cache, "chromium-*").OrderByDescending(path => path, StringComparer.Ordinal)
                .Select(path => Path.Combine(path, "chrome-linux64", "chrome")).FirstOrDefault(File.Exists)
            : null;
    }
}
