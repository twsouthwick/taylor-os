using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Pages;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Today;
using TayOs.Data;
using TayOs.Mail;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services.News;
using TayOs.Services;
using TayOs.Tests.Fakes;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using TayOs.Today;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TodayPaperTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 1, 30, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    private const string TodayModule = "./_content/TayOs.Panes/today.js";
    internal static readonly PaperSectionDescriptor Schedule = new("agenda", "Calendar", 10, PaperSectionPresentation.Schedule, KeepAll: true,
        Display: new("Today at a glance", "On the calendar", "Calendar", "No events today on your selected calendars."));
    internal static readonly PaperSectionDescriptor Inbox = new("mail", "Inbox", 20, PaperSectionPresentation.Correspondence,
        Display: new("Needs you", "From your Inbox", "Needs you", "No saved Needs you items.",
            "Copilot didn't choose any Inbox items for this edition.", "mail", "Open Mail")
        {
            UnavailableStoryLinkLabel = "Open in Mail",
            UnavailableStoryPrintNote = "Read it in Mail.",
            PrintStorySingular = "Needs you item",
            PrintStoryPlural = "Needs you items",
        });
    internal static readonly PaperSectionDescriptor Reports = new("news", "News", 30, PaperSectionPresentation.Reports,
        Display: new("Worth reading", "From your feeds", "News", "No saved stories match your News preferences.",
            "Copilot didn't choose any feed stories for this edition.", "news", "Open News")
        {
            PrintStorySingular = "feed story",
            PrintStoryPlural = "feed stories",
        });

    private static BunitContext CreatePaperContext()
    {
        var ui = new BunitContext();
        ui.Services.AddSingleton(new PaneRoutes([new TodayPaneView(), new MailPaneView(), new NewsPaneView()]));
        return ui;
    }

    private static ITayOsUser SignIn(BunitContext ui, IOwnerChanges changes)
    {
        var owner = Guid.NewGuid();
        var user = ui.CascadeUser(owner, changes);
        ui.AddAuthorization().SetAuthorized("reader").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        return user;
    }

    [Fact]
    public async Task BothLayoutsKeepTheSameEditionAndMarkTheActiveButton()
    {
        // Arrange
        var mail = new PaperCorrespondence(new("office", "Office", "lead", 2, "Sam Rivera", "Review the proofs", Now.AddHours(-3),
            "https://mail.example.com/lead"), "Confirm the proofs before the print run.");
        var subjectOnly = new PaperCorrespondence(new("office", "Office", "brief", 1, "Alex Kim", "The studio key", Now,
            "javascript:alert('private')"), null);
        var eventRow = new PaperAppointment(new("office", "work", "Work"), Event("Handoff", Now.AddHours(-2)));
        var news = new PaperReport([new("The library will pilot later hours.", ["article"])],
            [new("article", "https://ledger.example.com/library", "Civic Ledger", true)], false);

        var source = Substitute.For<ITodayPaperSource>();
        source.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>()).Returns(
            new TodayPaperEdition(Now, Pacific, null,
                [new(Schedule, new([eventRow], [])), new(Inbox, new([mail, subjectOnly], [])), new(Reports, new([news], []))], mail));
        var curations = Substitute.For<ITodayPaperCurations>();
        curations.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<CancellationToken>()).Returns(new TodayPaperCurationState(null, null));
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(ChangeTopic.Jobs).Returns(Microsoft.Extensions.FileProviders.NullChangeToken.Singleton);
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        ui.Services.AddSingleton(source).AddSingleton(curations).AddSingleton(Substitute.For<ITodayPaperSchedule>()).AddSingleton(changes)
            .AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        var user = SignIn(ui, changes);
        ui.JSInterop.SetupModule(TodayModule).Setup<string>("getTimeZone").SetResult(Pacific.Id);

        var page = ui.Render<TodayPaperPage>();
        page.WaitForState(() => page.FindAll(".paper-lead h2").FirstOrDefault()?.TextContent == "Review the proofs");
        var initialLead = page.Find(".paper-lead h2").TextContent;
        var editionDate = page.Find(".paper-edition-line time").GetAttribute("datetime");
        var editionLine = page.Find(".paper-edition-line").TextContent;
        var preparedAt = page.Find(".paper-edition-line span time").GetAttribute("datetime");
        var receivedTime = page.Find(".paper-lead .paper-byline time").TextContent;
        var columns = page.FindAll(".paper-columns > .paper-column")
            .Select(column => (Lead: column.QuerySelector(".paper-lead"), Appointment: column.QuerySelector(".paper-appointment"))).ToArray();
        var headlines = page.FindAll(".paper h2").Select(heading => heading.TextContent).ToArray();
        var toolbarHref = page.Find(".paper-toolbar a").GetAttribute("href");

        // Act
        await page.FindAll(".paper-layouts button")[1].ClickAsync(new());
        var deskLeads = page.FindAll(".paper-lead").ToArray();
        var deskHeading = page.Find(".paper-columns--desk section:first-child h2").TextContent;
        var deskButtons = PressedLayouts(page);
        var deskLead = page.Find("#paper-desk-lead").ParentElement!.TextContent;
        var inBrief = page.Find("section[aria-label='In brief']").TextContent;
        var scriptLinks = page.FindAll("[href^='javascript:']").ToArray();
        var ledgerLink = page.Find("a[href='https://ledger.example.com/library']").TextContent;
        var citation = page.Find(".paper-citation").TextContent;

        await page.FindAll(".paper-layouts button")[0].ClickAsync(new());

        // Assert
        Assert.Equal("Review the proofs", initialLead);
        Assert.Equal("2026-12-21", editionDate);
        Assert.Contains(Pacific.Id, editionLine);
        Assert.Equal(Now, DateTimeOffset.Parse(preparedAt!));
        Assert.Contains(TimeZoneInfo.ConvertTime(mail.Facts.ReceivedAt, Pacific).ToString("t"), receivedTime);
        Assert.Collection(columns,
            editorial => Assert.NotNull(editorial.Lead),
            rail => Assert.NotNull(rail.Appointment));
        Assert.Single(headlines, headline => headline == "Review the proofs");
        Assert.Equal("./", toolbarHref);
        Assert.Empty(deskLeads);
        Assert.Equal("Today at a glance", deskHeading);
        Assert.Equal(["false", "true"], deskButtons);
        Assert.Contains("Confirm the proofs", deskLead);
        Assert.Contains("Subject only", inBrief);
        Assert.Empty(scriptLinks);
        Assert.Equal("Civic Ledger", ledgerLink);
        Assert.Contains("feed excerpt", citation);
        Assert.Equal("Review the proofs", page.Find(".paper-lead h2").TextContent);
        Assert.Equal(["true", "false"], PressedLayouts(page));
        await source.Received(1).ReadAsync(user, Arg.Is<TimeZoneInfo>(zone => zone.Id == Pacific.Id), null, Arg.Any<CancellationToken>());
        Assert.Contains("Nothing runs until you ask", page.Find(".paper-curation-status").TextContent);
        await curations.DidNotReceiveWithAnyArgs().QueueAsync(default!, default!, default);
    }

    private static IEnumerable<string?> PressedLayouts<TComponent>(IRenderedComponent<TComponent> paper)
        where TComponent : Microsoft.AspNetCore.Components.IComponent =>
        paper.FindAll(".paper-layouts button").Select(button => button.GetAttribute("aria-pressed")).ToArray();

    [Fact]
    public async Task SparseEditionDistinguishesEmptyDisabledAndUnavailableSources()
    {
        // Arrange
        var edition = new TodayPaperEdition(Now, TimeZoneInfo.Utc, null,
            [new(Schedule, new([], [])),
             new(Inbox, new([], [new(PaperSourceState.Disabled, "Mail is disabled.")])),
             new(Reports, new([], [new(PaperSourceState.Failed, "Saved News data could not be loaded.")]))], null);
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;

        // Act
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, edition));

        // Assert
        Assert.Empty(paper.FindAll(".paper-lead, a[href='./mail']"));
        Assert.Contains("No events today on your selected calendars.", paper.Markup);
        Assert.Contains("Mail is disabled.", paper.Markup);
        Assert.Contains("Saved News data could not be loaded.", paper.Markup);
        Assert.DoesNotContain("No saved stories match", paper.Markup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachRegisteredSectionSuppliesItsOwnContentAndDisplay(bool curated)
    {
        // Arrange
        var lead = new PaperReport([new("Headline from the second desk", [])], [], false);
        var supporting = new PaperReport([new("Supporting report from the second desk", [])], [], false);
        var first = new PaperSectionDescriptor("first-desk", "First", 10, PaperSectionPresentation.Reports,
            Display: new("First desk", "First kicker", "First lead", "No first desk reports.", "First desk wasn't selected."));
        var second = new PaperSectionDescriptor("second-desk", "Second", 20, PaperSectionPresentation.Reports,
            Display: new("Second desk", "Second kicker", "Second lead", "No second desk reports.", PaneId: "news", LinkLabel: "Visit the second desk"));
        var edition = new TodayPaperEdition(Now, Pacific, null,
            [new(first, new([], [])), new(second, new([lead, supporting], []))], lead)
        {
            Curation = curated ? new(Now, "Two desks, one edition.", PaperLayout.FrontPage) : null,
        };
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;

        // Act
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, edition));

        // Assert
        foreach (var view in paper.FindAll("article.paper, .print-page"))
        {
            Assert.Equal(["Headline from the second desk", "First desk", "Second desk"],
                view.QuerySelectorAll("h2").Select(heading => heading.TextContent));
            Assert.Contains("The lead / Second lead", view.TextContent);
            Assert.Contains(curated ? "First desk wasn't selected." : "No first desk reports.", view.TextContent);
            Assert.Contains("Supporting report from the second desk", view.TextContent);
        }
        Assert.Equal("Visit the second desk", paper.Find("article.paper a[href='./news']").TextContent);
        Assert.Equal("paper-story-second-desk-1", paper.Find("article.paper li[id]").Id);
        Assert.NotNull(paper.Find(".print-page [data-fit-id='second-desk-1']"));
    }

    [Fact]
    public async Task RegisteredPluginSectionRendersWithoutItsOwnPaneOrRenderer()
    {
        // Arrange
        var host = Host.CreateApplicationBuilder();
        host.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        host.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        host.TayOs.AddToday().AddTodayPaperContributor<TestPaperContributor>();
        await using var services = host.Services.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var edition = await scope.ServiceProvider.GetRequiredService<ITodayPaperSource>()
            .ReadAsync(Substitute.For<ITayOsUser>(), Pacific, null, default);

        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, edition));
        var leadTitle = paper.Find(".paper-lead h2").TextContent;
        var frontPage = paper.Find(".paper").TextContent;
        var otherSections = paper.FindAll(".paper-columns .paper-section:not(.paper-lead)").ToArray();

        // Act
        await paper.FindAll(".paper-layouts button")[1].ClickAsync(new());

        // Assert
        var section = Assert.Single(edition.Sections);
        Assert.Equal("test-library", section.Descriptor.Id);
        Assert.Same(Assert.Single(section.Content.Items), edition.Lead);
        Assert.Equal("Library hours", leadTitle);
        Assert.Contains("Check today's hours before leaving.", frontPage);
        Assert.Empty(otherSections);
        var printSection = Assert.Single(paper.FindAll(".paper-print-source .print-column .print-section"),
            section => section.QuerySelector("h2")?.TextContent == "Library");
        Assert.False(printSection.HasAttribute("data-fit-move"));
        Assert.Contains("The library closes at six.", printSection.TextContent);
    }

    [Fact]
    public async Task TheMastheadShowsTheForecastWithoutCreditsOnScreenAndInPrint()
    {
        // Arrange
        const string line = "Home · High 54°F · Low 41°F · 40% chance of precipitation";
        var forecast = new TodayPaperEdition(Now, Pacific, null, [], null) { Masthead = [new(line)] };
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;

        // Act
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, forecast));

        // Assert
        Assert.Equal(line, paper.Find(".paper-edition-line .paper-masthead-text").TextContent);
        Assert.Equal(line, paper.Find(".print-edition-line .print-masthead-text").TextContent);
        Assert.DoesNotContain("Weather data by", paper.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CC BY", paper.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheMastheadOmitsWeatherWithoutAForecastSource()
    {
        // Arrange
        var empty = new TodayPaperEdition(Now, Pacific, null, [], null);
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;

        // Act
        var missing = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, empty));

        // Assert
        Assert.Empty(missing.FindAll(".paper-masthead-text, .print-masthead-text"));
        Assert.DoesNotContain("weather", missing.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheMastheadReportsAnUnavailableForecastOnScreenAndInPrint()
    {
        // Arrange
        var failed = new TodayPaperEdition(Now, Pacific, null, [], null)
        {
            Masthead = [new(null, "The weather forecast could not be loaded.")],
        };
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;

        // Act
        var unavailable = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, failed));

        // Assert
        Assert.Equal("The weather forecast could not be loaded.", unavailable.Find(".paper-masthead .paper-zone-note").TextContent);
        Assert.Equal("The weather forecast could not be loaded.", unavailable.Find(".print-masthead .print-source-note").TextContent);
    }

    [Fact]
    public async Task PageShowsTheCuratedEditionWithoutOverridingTheReadersLayoutAndKeepsItWhenCurationFails()
    {
        // Arrange
        var baseline = CurationEdition(out var proofs, out _);
        var lead = proofs with { FullText = new(PaperFullTextState.Loaded, "<script>alert(1)</script>\nSee you at nine.") };
        var snapshot = WithStories(WithStories(baseline, Inbox, lead), Reports) with
        {
            Lead = lead,
            Curation = new(Now, "Proofs are due before the handoff.", PaperLayout.DeskEdition)
        };
        var source = Substitute.For<ITodayPaperSource>();
        source.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>()).Returns(baseline);
        var curations = Substitute.For<ITodayPaperCurations>();
        curations.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<CancellationToken>()).Returns(
            new TodayPaperCurationState(snapshot, new(WorkItemStatus.Completed, "Done", Now)),
            new TodayPaperCurationState(snapshot, new(WorkItemStatus.Failed, "Copilot is unavailable.", Now)));
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(ChangeTopic.Jobs).Returns(Microsoft.Extensions.FileProviders.NullChangeToken.Singleton);
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        ui.Services.AddSingleton(source).AddSingleton(curations).AddSingleton(Substitute.For<ITodayPaperSchedule>()).AddSingleton(changes)
            .AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        SignIn(ui, changes);
        ui.JSInterop.SetupModule(TodayModule).Setup<string>("getTimeZone").SetResult(Pacific.Id);

        var page = ui.Render<TodayPaperPage>();
        page.WaitForState(() => page.FindAll(".paper-standfirst").FirstOrDefault()?.TextContent == "Proofs are due before the handoff.");
        var initialStandfirst = page.Find(".paper-standfirst").TextContent;
        var initialLayout = PressedLayouts(page);
        var fullText = page.Find(".paper-full-text").TextContent;
        var scriptElements = page.FindAll(".paper-full-text script").ToArray();
        var initialMarkup = page.Markup;
        var initialReads = source.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ITodayPaperSource.ReadAsync)
            && call.GetArguments()[2] is null);
        await page.FindAll(".paper-layouts button")[0].ClickAsync(new());

        // Act
        await page.Find(".paper-curation button").ClickAsync(new());

        // Assert
        Assert.Equal("Proofs are due before the handoff.", initialStandfirst);
        Assert.Equal(["false", "true"], initialLayout);
        Assert.Equal("<script>alert(1)</script>\nSee you at nine.", fullText);
        Assert.Empty(scriptElements);
        Assert.Contains("Copilot didn't choose any feed stories", initialMarkup);
        Assert.Equal(1, initialReads);
        await curations.Received(1).QueueAsync(Arg.Any<ITayOsUser>(), Arg.Is<TimeZoneInfo>(zone => zone.Id == Pacific.Id), Arg.Any<CancellationToken>());
        page.WaitForAssertion(() => Assert.Contains("Copilot couldn't curate this edition: Copilot is unavailable. Showing the last curated edition.",
            page.Find(".paper-curation-status").TextContent));
        Assert.Equal(["true", "false"], PressedLayouts(page));
        Assert.Equal("Proofs are due before the handoff.", page.Find(".paper-standfirst").TextContent);
        await source.Received(1).ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CuratingAfterMidnightRefreshesTheDayAndStatusRecoversAfterAReadFailure()
    {
        // Arrange
        var yesterday = CurationEdition(out _, out _);
        var today = yesterday with { PreparedAt = Now.AddDays(1) };
        var snapshot = WithStories(today, Reports) with
        {
            Curation = new(today.PreparedAt, "Proofs are due today.", PaperLayout.FrontPage)
        };
        var source = Substitute.For<ITodayPaperSource>();
        source.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>()).Returns(yesterday, today);
        var curations = Substitute.For<ITodayPaperCurations>();
        curations.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<CancellationToken>()).Returns(
            _ => throw new PersistenceAccessException(new IOException()),
            _ => Task.FromResult(new TodayPaperCurationState(snapshot, new(WorkItemStatus.Completed, "Done", today.PreparedAt))));
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(ChangeTopic.Jobs).Returns(Microsoft.Extensions.FileProviders.NullChangeToken.Singleton);
        var clock = new FakeTimeProvider(Now);
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        ui.Services.AddSingleton(source).AddSingleton(curations).AddSingleton(Substitute.For<ITodayPaperSchedule>()).AddSingleton(changes).AddSingleton<TimeProvider>(clock);
        SignIn(ui, changes);
        ui.JSInterop.SetupModule(TodayModule).Setup<string>("getTimeZone").SetResult(Pacific.Id);

        var page = ui.Render<TodayPaperPage>();
        page.WaitForState(() => page.FindAll(".paper-curation-status").FirstOrDefault()?.TextContent
            .Contains("couldn't be loaded", StringComparison.Ordinal) == true);
        var initialStatus = page.Find(".paper-curation-status").TextContent;
        var initialStandfirsts = page.FindAll(".paper-standfirst").ToArray();
        clock.Advance(TimeSpan.FromDays(1));

        // Act
        await page.Find(".paper-curation button").ClickAsync(new());

        // Assert
        Assert.Contains("couldn't be loaded", initialStatus);
        Assert.Empty(initialStandfirsts);
        page.WaitForAssertion(() => Assert.Equal("Curated by Copilot.", page.Find(".paper-curation-status").TextContent));
        Assert.Equal("Proofs are due today.", page.Find(".paper-standfirst").TextContent);
        await source.Received(2).ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnEnabledDailyScheduleReplacesTheOnDemandCopyAndSavingKeepsTheChosenTimeAndZone()
    {
        // Arrange
        var source = Substitute.For<ITodayPaperSource>();
        source.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>()).Returns(CurationEdition(out _, out _));
        var curations = Substitute.For<ITodayPaperCurations>();
        curations.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<CancellationToken>()).Returns(new TodayPaperCurationState(null, null));
        var schedule = Substitute.For<ITodayPaperSchedule>();
        schedule.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<CancellationToken>()).Returns((TodayPaperScheduleSettings?)null);
        var next = new DateTimeOffset(2026, 12, 22, 14, 30, 0, TimeSpan.Zero);
        schedule.SaveAsync(Arg.Any<ITayOsUser>(), true, new TimeOnly(6, 30), Pacific.Id, Arg.Any<CancellationToken>())
            .Returns(new TodayPaperScheduleSettings(true, new(6, 30), Pacific.Id, next, null));
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(ChangeTopic.Jobs).Returns(Microsoft.Extensions.FileProviders.NullChangeToken.Singleton);
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        ui.Services.AddSingleton(source).AddSingleton(curations).AddSingleton(schedule).AddSingleton(changes)
            .AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        SignIn(ui, changes);
        ui.JSInterop.SetupModule(TodayModule).Setup<string>("getTimeZone").SetResult(Pacific.Id);

        var page = ui.Render<TodayPaperPage>();
        page.WaitForState(() => page.FindAll(".paper-schedule-status").FirstOrDefault()?.TextContent == "Daily curation is off.");
        var initialSchedule = page.Find(".paper-schedule-status").TextContent;
        var initialCuration = page.Find(".paper-curation-status").TextContent;
        var selectedZone = page.Find(".paper-schedule select").GetAttribute("value");
        await page.Find(".paper-schedule input[type=checkbox]").ChangeAsync(new() { Value = true });
        await page.Find(".paper-schedule input[type=time]").ChangeAsync(new() { Value = "06:30" });

        // Act
        await page.Find(".paper-schedule button").ClickAsync(new());

        // Assert
        Assert.Equal("Daily curation is off.", initialSchedule);
        Assert.Contains("Nothing runs until you ask", initialCuration);
        Assert.Equal(Pacific.Id, selectedZone);
        await schedule.Received(1).SaveAsync(Arg.Any<ITayOsUser>(), true, new TimeOnly(6, 30), Pacific.Id, Arg.Any<CancellationToken>());
        var status = page.Find(".paper-schedule-status").TextContent;
        Assert.Contains($"every day at {new TimeOnly(6, 30):t} ({Pacific.Id})", status);
        Assert.Contains($"Next: {TimeZoneInfo.ConvertTime(next, Pacific):ddd, MMM d}", status);
        Assert.DoesNotContain("Nothing runs until you ask", page.Find(".paper-curation-status").TextContent);
        Assert.Contains("on schedule", page.Find(".paper-curation-status").TextContent);
    }

    [Fact]
    public async Task BackgroundUpdatesMoveAnOpenPageToTheNewDayAndRefreshScheduleStatusWithoutLosingEdits()
    {
        // Arrange
        var yesterday = CurationEdition(out _, out _);
        var today = yesterday with { PreparedAt = Now.AddDays(1) };
        var snapshot = WithStories(today, Reports) with
        {
            Curation = new(today.PreparedAt, "Proofs are due today.", PaperLayout.FrontPage)
        };
        var source = Substitute.For<ITodayPaperSource>();
        source.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>()).Returns(yesterday, today);
        var curations = Substitute.For<ITodayPaperCurations>();
        curations.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<CancellationToken>()).Returns(new TodayPaperCurationState(null, null),
            new TodayPaperCurationState(snapshot, new(WorkItemStatus.Completed, "Done", today.PreparedAt)));
        var due = Now.AddMinutes(-1);
        var tomorrow = Now.AddDays(1);
        var schedule = Substitute.For<ITodayPaperSchedule>();
        schedule.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<CancellationToken>()).Returns(
            new TodayPaperScheduleSettings(true, new(6, 0), Pacific.Id, due, null),
            new TodayPaperScheduleSettings(true, new(6, 0), Pacific.Id, tomorrow, null));
        using var jobsChanged = new CancellationTokenSource();
        using var scheduleChanged = new CancellationTokenSource();
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(ChangeTopic.Jobs).Returns(new Microsoft.Extensions.Primitives.CancellationChangeToken(jobsChanged.Token),
            Microsoft.Extensions.FileProviders.NullChangeToken.Singleton);
        changes.Watch(ChangeTopic.TodayPaperSchedule).Returns(
            new Microsoft.Extensions.Primitives.CancellationChangeToken(scheduleChanged.Token),
            Microsoft.Extensions.FileProviders.NullChangeToken.Singleton);
        var clock = new FakeTimeProvider(Now);
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        ui.Services.AddSingleton(source).AddSingleton(curations).AddSingleton(schedule).AddSingleton(changes)
            .AddSingleton<TimeProvider>(clock);
        SignIn(ui, changes);
        ui.JSInterop.SetupModule(TodayModule).Setup<string>("getTimeZone").SetResult(Pacific.Id);

        var page = ui.Render<TodayPaperPage>();
        page.WaitForState(() => page.FindAll(".paper-schedule-status").FirstOrDefault()?.TextContent
            .Contains("queuing today's edition", StringComparison.Ordinal) == true);
        var initialStatus = page.Find(".paper-schedule-status").TextContent;
        await page.Find(".paper-schedule input[type=time]").ChangeAsync(new() { Value = "07:15" });

        // Act
        await page.InvokeAsync(scheduleChanged.Cancel);
        var nextStatus = $"Next: {TimeZoneInfo.ConvertTime(tomorrow, Pacific):ddd, MMM d}";
        page.WaitForState(() => page.FindAll(".paper-schedule-status").FirstOrDefault()?.TextContent
            .Contains(nextStatus, StringComparison.Ordinal) == true);
        var refreshedStatus = page.Find(".paper-schedule-status").TextContent;
        var draftTime = page.Find(".paper-schedule input[type=time]").GetAttribute("value");

        clock.Advance(TimeSpan.FromDays(1));
        await page.InvokeAsync(jobsChanged.Cancel);

        // Assert
        Assert.Contains("queuing today's edition", initialStatus);
        Assert.Contains(nextStatus, refreshedStatus);
        Assert.Equal("07:15", draftTime);
        page.WaitForAssertion(() => Assert.Equal("Proofs are due today.", page.Find(".paper-standfirst").TextContent));
        Assert.Equal("Curated by Copilot.", page.Find(".paper-curation-status").TextContent);
        await source.Received(2).ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FailedCurationWithoutAnEarlierEditionKeepsTheBaselineAndLinksUnavailableMessagesToMail()
    {
        // Arrange
        var baseline = CurationEdition(out var proofs, out _);
        var story = proofs with
        {
            Facts = proofs.Facts with { WebLink = null },
            FullText = new(PaperFullTextState.Unavailable, "The message changed or left Needs you after the edition was prepared.")
        };
        var unavailable = WithStories(baseline, Inbox, story) with { Lead = story };
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;

        // Act
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, unavailable));

        // Assert
        Assert.Contains("Full message unavailable", paper.Find(".paper-lead").TextContent);
        Assert.Contains("Saved briefing summary · Not the full message", paper.Find(".paper-lead").TextContent);
        Assert.NotNull(paper.Find(".paper-lead a[href='./mail']"));
        Assert.Empty(paper.FindAll(".paper-full-text, .paper-standfirst"));
    }

    [Fact]
    public async Task LegalPreviewShowsTheMeasuredOmissionsAndPrintsTheFittedSheet()
    {
        // Arrange
        var edition = PrintEdition();
        await using var ui = CreatePaperContext();
        var module = PrintModule(ui);
        var fit = module.Setup<PaperPrintFit?>("fit", _ => true);
        fit.SetResult(new(PaperPrintFit.Fits, ["news-0"], ["mail-0"], null) { Details = ["agenda-0:detail"] });
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, edition));
        var initialPanels = paper.FindAll(".paper-print-panel").ToArray();
        var initialFits = fit.Invocations.ToArray();
        var printSource = paper.Find(".paper-print-source").InnerHtml;

        // Act
        await paper.Find(".paper-preview-toggle").ClickAsync(new());
        await paper.Find(".paper-print-action").ClickAsync(new());

        // Assert
        Assert.Empty(initialPanels);
        Assert.Single(initialFits);
        Assert.Contains("data-fit-summary", printSource);
        Assert.True(paper.Find("article.paper").HasAttribute("hidden"));
        Assert.Contains("Fits on one Legal sheet", paper.Find(".paper-print-status").TextContent);
        Assert.Contains("choose Legal", paper.Find(".paper-print-panel").TextContent);
        var omissions = paper.Find(".paper-print-omissions").TextContent;
        Assert.Contains("Not in full on the sheet", omissions);
        Assert.Contains("Review the proofs", omissions);
        Assert.Contains("The library will pilot later hours.", omissions);
        Assert.Contains("Handoff", omissions);
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "printSheet");
    }

    [Fact]
    public async Task LegalPreviewRefitsTheSameEditionWhenTheLayoutChanges()
    {
        // Arrange
        var edition = PrintEdition();
        await using var ui = CreatePaperContext();
        var module = PrintModule(ui);
        var fit = module.Setup<PaperPrintFit?>("fit", _ => true);
        fit.SetResult(new(PaperPrintFit.Fits, ["news-0"], ["mail-0"], null) { Details = ["agenda-0:detail"] });
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, edition));
        await paper.Find(".paper-preview-toggle").ClickAsync(new());
        fit.SetResult(new(PaperPrintFit.Overflow, [], [], "The schedule column needs 0.4 in more."));

        // Act
        await paper.FindAll(".paper-layouts button")[1].ClickAsync(new());
        const string overflowMessage = "can't be printed on one Legal sheet. The schedule column needs 0.4 in more.";
        paper.WaitForState(() => paper.FindAll(".paper-print-status").FirstOrDefault()?.TextContent
            .Contains(overflowMessage, StringComparison.Ordinal) == true);
        var deskStatus = paper.Find(".paper-print-status").TextContent;
        var deskFitCount = fit.Invocations.Count;
        var deskPrintDisabled = paper.Find(".paper-print-action").HasAttribute("disabled");
        var deskSource = paper.Find(".paper-print-source").InnerHtml;
        var deskEdition = paper.Instance.Edition;

        fit.SetResult(new(PaperPrintFit.Fits, [], ["mail-0"], null));
        await paper.FindAll(".paper-layouts button")[0].ClickAsync(new());

        // Assert
        Assert.Contains(overflowMessage, deskStatus);
        Assert.Equal(2, deskFitCount);
        Assert.True(deskPrintDisabled);
        Assert.Contains("print-page--desk", deskSource);
        Assert.Same(edition, deskEdition);
        paper.WaitForAssertion(() => Assert.False(paper.Find(".paper-print-action").HasAttribute("disabled")));
        Assert.DoesNotContain("whole edition", paper.Find(".paper-print-status").TextContent);
    }

    [Fact]
    public async Task FollowingAnOmissionLeavesLegalPreviewAndRevealsTheStory()
    {
        // Arrange
        var edition = PrintEdition();
        await using var ui = CreatePaperContext();
        var module = PrintModule(ui);
        module.Setup<PaperPrintFit?>("fit", _ => true).SetResult(new(PaperPrintFit.Fits, [], ["mail-0"], null));
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, edition));
        await paper.Find(".paper-preview-toggle").ClickAsync(new());

        // Act
        await paper.Find(".paper-print-omissions .paper-link").ClickAsync(new());

        // Assert
        Assert.Empty(paper.FindAll(".paper-print-panel"));
        Assert.False(paper.Find("article.paper").HasAttribute("hidden"));
        paper.WaitForAssertion(() => Assert.Equal("paper-story-mail-0",
            Assert.Single(module.Invocations, invocation => invocation.Identifier == "reveal").Arguments[0]));
        Assert.NotNull(paper.Find("#paper-story-mail-0"));
    }

    private static TodayPaperEdition PrintEdition()
    {
        var baseline = CurationEdition(out var proofs, out var invoice);
        var lead = proofs with { FullText = new(PaperFullTextState.Loaded, "Line one") };
        return WithStories(baseline, Inbox, lead, invoice) with { Lead = lead };
    }

    private static BunitJSModuleInterop PrintModule(BunitContext ui)
    {
        var module = ui.JSInterop.SetupModule("./_content/TayOs.Panes/today-paper.js");
        module.SetupVoid("printSheet").SetVoidResult();
        module.SetupVoid("release").SetVoidResult();
        module.SetupVoid("reveal", _ => true).SetVoidResult();
        return module;
    }

    private static TodayPaperEdition CurationEdition(out PaperCorrespondence proofs, out PaperCorrespondence invoice)
    {
        proofs = new PaperCorrespondence(new("office", "Office", "proofs", 2, "Sam Rivera", "Review the proofs", Now.AddHours(-3),
            "https://mail.example.com/proofs"), "Confirm the proofs before the print run.");
        invoice = new PaperCorrespondence(new("office", "Office", "invoice", 1, "Billing", "Invoice", Now.AddHours(-4), null), null);
        var appointment = new PaperAppointment(new("office", "work", "Work"), Event("Handoff", Now.AddHours(1)));
        var news = new PaperReport([new("The library will pilot later hours.", ["article"])],
            [new("article", "https://ledger.example.com/library", "Civic Ledger", false)], false);
        return new(Now, Pacific, null,
            [new(Schedule, new([appointment], [])), new(Inbox, new([proofs, invoice], [])), new(Reports, new([news], []))], proofs);
    }

    [Fact]
    public async Task AnOpenPageDropsTheStandfirstWhenTheCurationExpires()
    {
        // Arrange
        var clock = new TimerCountingClock(Now);
        await using var ui = CreatePaperContext();
        ExpiringCuration(ui, clock);
        var page = ui.Render<TodayPaperPage>();
        page.WaitForState(() => page.FindAll(".paper-standfirst").FirstOrDefault()?.TextContent == "Proofs are due before the handoff.");
        var firstStandfirst = page.Find(".paper-standfirst").TextContent;

        // Act
        clock.Advance(TimeSpan.FromHours(1));

        // Assert
        Assert.Equal("Proofs are due before the handoff.", firstStandfirst);
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".paper-standfirst")));
    }

    [Fact]
    public async Task ClosingThePageReleasesItsExpiryTimer()
    {
        // Arrange
        var clock = new TimerCountingClock(Now);
        await using var ui = CreatePaperContext();
        ExpiringCuration(ui, clock);
        var page = ui.Render<TodayPaperPage>();
        page.WaitForState(() => clock.ActiveTimers == 1);
        var timersBeforeClose = clock.ActiveTimers;

        // Act
        await ui.DisposeComponentsAsync();

        // Assert
        Assert.Equal(1, timersBeforeClose);
        Assert.Equal(0, clock.ActiveTimers);
    }

    // A curated edition whose curation expires in an hour; the fake reader drops it once that passes, as the real one does.
    private static ITodayPaperCurations ExpiringCuration(BunitContext ui, TimerCountingClock clock)
    {
        var baseline = CurationEdition(out _, out _);
        var expires = Now.AddHours(1);
        var curated = baseline with { Curation = new(Now, "Proofs are due before the handoff.", PaperLayout.FrontPage) { ExpiresAt = expires } };
        var source = Substitute.For<ITodayPaperSource>();
        source.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>()).Returns(baseline);
        var curations = Substitute.For<ITodayPaperCurations>();
        curations.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(new TodayPaperCurationState(
            clock.GetUtcNow() < expires ? curated : curated with { Curation = null }, new(WorkItemStatus.Completed, "Done", Now))));
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(ChangeTopic.Jobs).Returns(Microsoft.Extensions.FileProviders.NullChangeToken.Singleton);
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        ui.Services.AddSingleton(source).AddSingleton(curations).AddSingleton(Substitute.For<ITodayPaperSchedule>()).AddSingleton(changes)
            .AddSingleton<TimeProvider>(clock);
        SignIn(ui, changes);
        ui.JSInterop.SetupModule(TodayModule).Setup<string>("getTimeZone").SetResult(Pacific.Id);
        return curations;
    }

    private static TodayPaperEdition WithStories(TodayPaperEdition edition, PaperSectionDescriptor descriptor, params PaperStory[] stories) =>
        edition with
        {
            Sections = edition.Sections.Select(section => section.Descriptor == descriptor
                ? section with { Content = section.Content with { Items = stories } } : section).ToArray(),
        };

    private static CalendarEvent Event(string title, DateTimeOffset start) =>
        new(title, null, title, start, start.AddMinutes(45), null, null, "busy", "accepted", false);

    /// <summary>A fake clock that counts its timers that haven't been disposed.</summary>
    private sealed class TimerCountingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int _active;

        public int ActiveTimers => Volatile.Read(ref _active);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _active);
            return new Counted(base.CreateTimer(callback, state, dueTime, period), this);
        }

        private sealed class Counted(ITimer inner, TimerCountingClock clock) : ITimer
        {
            private int _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    Interlocked.Decrement(ref clock._active);
                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
