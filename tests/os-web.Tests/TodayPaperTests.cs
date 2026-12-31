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
        page.WaitForAssertion(() => Assert.Equal("Review the proofs", page.Find(".paper-lead h2").TextContent));
        Assert.Equal("2026-12-21", page.Find(".paper-edition-line time").GetAttribute("datetime"));
        Assert.Contains(Pacific.Id, page.Find(".paper-edition-line").TextContent);
        Assert.Equal(Now, DateTimeOffset.Parse(page.Find(".paper-edition-line span time").GetAttribute("datetime")!));
        Assert.Contains(TimeZoneInfo.ConvertTime(mail.Facts.ReceivedAt, Pacific).ToString("t"),
            page.Find(".paper-lead .paper-byline time").TextContent);
        Assert.Collection(page.FindAll(".paper-columns > .paper-column"),
            editorial => Assert.NotNull(editorial.QuerySelector(".paper-lead")),
            rail => Assert.NotNull(rail.QuerySelector(".paper-appointment")));
        Assert.Single(page.FindAll(".paper h2"), heading => heading.TextContent == "Review the proofs");
        Assert.Equal("./", page.Find(".paper-toolbar a").GetAttribute("href"));

        await page.FindAll(".paper-layouts button")[1].ClickAsync(new());
        Assert.Empty(page.FindAll(".paper-lead"));
        Assert.Equal("Today at a glance", page.Find(".paper-columns--desk section:first-child h2").TextContent);
        Assert.Equal(["false", "true"], page.FindAll(".paper-layouts button").Select(button => button.GetAttribute("aria-pressed")));
        Assert.Contains("Confirm the proofs", page.Find("#paper-desk-lead").ParentElement!.TextContent);
        Assert.Contains("Subject only", page.Find("section[aria-label='In brief']").TextContent);
        Assert.Empty(page.FindAll("[href^='javascript:']"));
        Assert.Equal("Civic Ledger", page.Find("a[href='https://ledger.example.com/library']").TextContent);
        Assert.Contains("feed excerpt", page.Find(".paper-citation").TextContent);

        await page.FindAll(".paper-layouts button")[0].ClickAsync(new());
        Assert.Equal("Review the proofs", page.Find(".paper-lead h2").TextContent);
        Assert.Equal(["true", "false"], page.FindAll(".paper-layouts button").Select(button => button.GetAttribute("aria-pressed")));
        await source.Received(1).ReadAsync(user, Arg.Is<TimeZoneInfo>(zone => zone.Id == Pacific.Id), null, Arg.Any<CancellationToken>());
        Assert.Contains("Nothing runs until you ask", page.Find(".paper-curation-status").TextContent);
        await curations.DidNotReceiveWithAnyArgs().QueueAsync(default!, default!, default);
    }

    [Fact]
    public async Task SparseEditionDistinguishesEmptyDisabledAndUnavailableSources()
    {
        var edition = new TodayPaperEdition(Now, TimeZoneInfo.Utc, null,
            [new(Schedule, new([], [])),
             new(Inbox, new([], [new(PaperSourceState.Disabled, "Mail is disabled.")])),
             new(Reports, new([], [new(PaperSourceState.Failed, "Saved News data could not be loaded.")]))], null);
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, edition));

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
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, edition));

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
        var host = Host.CreateApplicationBuilder();
        host.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        host.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        host.TayOs.AddToday().AddTodayPaperContributor<TestPaperContributor>();
        await using var services = host.Services.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var edition = await scope.ServiceProvider.GetRequiredService<ITodayPaperSource>()
            .ReadAsync(Substitute.For<ITayOsUser>(), Pacific, null, default);

        var section = Assert.Single(edition.Sections);
        Assert.Equal("test-library", section.Descriptor.Id);
        Assert.Same(Assert.Single(section.Content.Items), edition.Lead);
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, edition));
        Assert.Equal("Library hours", paper.Find(".paper-lead h2").TextContent);
        Assert.Contains("Check today's hours before leaving.", paper.Find(".paper").TextContent);
        Assert.Empty(paper.FindAll(".paper-columns .paper-section:not(.paper-lead)"));

        await paper.FindAll(".paper-layouts button")[1].ClickAsync(new());
        var printSection = Assert.Single(paper.FindAll(".paper-print-source .print-column .print-section"),
            section => section.QuerySelector("h2")?.TextContent == "Library");
        Assert.False(printSection.HasAttribute("data-fit-move"));
        Assert.Contains("The library closes at six.", printSection.TextContent);
    }

    [Fact]
    public async Task TheMastheadShowsTheForecastWithoutCreditsOnScreenAndInPrint()
    {
        var empty = new TodayPaperEdition(Now, Pacific, null, [], null);
        const string line = "Home · High 54°F · Low 41°F · 40% chance of precipitation";
        var forecast = empty with { Masthead = [new(line)] };
        var failed = empty with { Masthead = [new(null, "The weather forecast could not be loaded.")] };
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;

        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, forecast));
        Assert.Equal(line, paper.Find(".paper-edition-line .paper-masthead-text").TextContent);
        Assert.Equal(line, paper.Find(".print-edition-line .print-masthead-text").TextContent);
        Assert.DoesNotContain("Weather data by", paper.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CC BY", paper.Markup, StringComparison.OrdinalIgnoreCase);

        var missing = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, empty));
        Assert.Empty(missing.FindAll(".paper-masthead-text, .print-masthead-text"));
        Assert.DoesNotContain("weather", missing.Markup, StringComparison.OrdinalIgnoreCase);

        var unavailable = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, failed));
        Assert.Equal("The weather forecast could not be loaded.", unavailable.Find(".paper-masthead .paper-zone-note").TextContent);
        Assert.Equal("The weather forecast could not be loaded.", unavailable.Find(".print-masthead .print-source-note").TextContent);
    }

    [Fact]
    public async Task PageShowsTheCuratedEditionWithoutOverridingTheReadersLayoutAndKeepsItWhenCurationFails()
    {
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
        page.WaitForAssertion(() => Assert.Equal("Proofs are due before the handoff.", page.Find(".paper-standfirst").TextContent));
        Assert.Equal(["false", "true"], page.FindAll(".paper-layouts button").Select(button => button.GetAttribute("aria-pressed")));
        Assert.Equal("<script>alert(1)</script>\nSee you at nine.", page.Find(".paper-full-text").TextContent);
        Assert.Empty(page.FindAll(".paper-full-text script"));
        Assert.Contains("Copilot didn't choose any feed stories", page.Markup);
        await source.Received(1).ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>());

        await page.FindAll(".paper-layouts button")[0].ClickAsync(new());
        await page.Find(".paper-curation button").ClickAsync(new());
        await curations.Received(1).QueueAsync(Arg.Any<ITayOsUser>(), Arg.Is<TimeZoneInfo>(zone => zone.Id == Pacific.Id), Arg.Any<CancellationToken>());
        page.WaitForAssertion(() => Assert.Contains("Copilot couldn't curate this edition: Copilot is unavailable. Showing the last curated edition.",
            page.Find(".paper-curation-status").TextContent));
        Assert.Equal(["true", "false"], page.FindAll(".paper-layouts button").Select(button => button.GetAttribute("aria-pressed")));
        Assert.Equal("Proofs are due before the handoff.", page.Find(".paper-standfirst").TextContent);
        await source.Received(1).ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CuratingAfterMidnightRefreshesTheDayAndStatusRecoversAfterAReadFailure()
    {
        var yesterday = CurationEdition(out var proofs, out _);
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
        page.WaitForAssertion(() => Assert.Contains("couldn't be loaded", page.Find(".paper-curation-status").TextContent));
        Assert.Empty(page.FindAll(".paper-standfirst"));

        clock.Advance(TimeSpan.FromDays(1));
        await page.Find(".paper-curation button").ClickAsync(new());

        page.WaitForAssertion(() => Assert.Equal("Curated by Copilot.", page.Find(".paper-curation-status").TextContent));
        Assert.Equal("Proofs are due today.", page.Find(".paper-standfirst").TextContent);
        await source.Received(2).ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnEnabledDailyScheduleReplacesTheOnDemandCopyAndSavingKeepsTheChosenTimeAndZone()
    {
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
        page.WaitForAssertion(() => Assert.Equal("Daily curation is off.", page.Find(".paper-schedule-status").TextContent));
        Assert.Contains("Nothing runs until you ask", page.Find(".paper-curation-status").TextContent);
        Assert.Equal(Pacific.Id, page.Find(".paper-schedule select").GetAttribute("value"));

        await page.Find(".paper-schedule input[type=checkbox]").ChangeAsync(new() { Value = true });
        await page.Find(".paper-schedule input[type=time]").ChangeAsync(new() { Value = "06:30" });
        await page.Find(".paper-schedule button").ClickAsync(new());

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
        page.WaitForAssertion(() => Assert.Contains("queuing today's edition", page.Find(".paper-schedule-status").TextContent));
        await page.Find(".paper-schedule input[type=time]").ChangeAsync(new() { Value = "07:15" });

        await page.InvokeAsync(scheduleChanged.Cancel);
        page.WaitForAssertion(() => Assert.Contains($"Next: {TimeZoneInfo.ConvertTime(tomorrow, Pacific):ddd, MMM d}",
            page.Find(".paper-schedule-status").TextContent));
        Assert.Equal("07:15", page.Find(".paper-schedule input[type=time]").GetAttribute("value"));

        clock.Advance(TimeSpan.FromDays(1));
        await page.InvokeAsync(jobsChanged.Cancel);
        page.WaitForAssertion(() => Assert.Equal("Proofs are due today.", page.Find(".paper-standfirst").TextContent));
        Assert.Equal("Curated by Copilot.", page.Find(".paper-curation-status").TextContent);
        await source.Received(2).ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FailedCurationWithoutAnEarlierEditionKeepsTheBaselineAndLinksUnavailableMessagesToMail()
    {
        var baseline = CurationEdition(out var proofs, out _);
        var story = proofs with
        {
            Facts = proofs.Facts with { WebLink = null },
            FullText = new(PaperFullTextState.Unavailable, "The message changed or left Needs you after the edition was prepared.")
        };
        var unavailable = WithStories(baseline, Inbox, story) with { Lead = story };
        await using var ui = CreatePaperContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, unavailable));

        Assert.Contains("Full message unavailable", paper.Find(".paper-lead").TextContent);
        Assert.Contains("Saved briefing summary · Not the full message", paper.Find(".paper-lead").TextContent);
        Assert.NotNull(paper.Find(".paper-lead a[href='./mail']"));
        Assert.Empty(paper.FindAll(".paper-full-text, .paper-standfirst"));
    }

    [Fact]
    public async Task LegalPreviewShowsTheMeasuredOmissionsAndRefitsTheSameEditionWhenTheLayoutChanges()
    {
        var baseline = CurationEdition(out var proofs, out var invoice);
        var lead = proofs with { FullText = new(PaperFullTextState.Loaded, "Line one") };
        var edition = WithStories(baseline, Inbox, lead, invoice) with { Lead = lead };
        await using var ui = CreatePaperContext();
        var module = ui.JSInterop.SetupModule("./_content/TayOs.Panes/today-paper.js");
        var fit = module.Setup<PaperPrintFit?>("fit", _ => true);
        fit.SetResult(new(PaperPrintFit.Fits, ["news-0"], ["mail-0"], null) { Details = ["agenda-0:detail"] });
        module.SetupVoid("printSheet").SetVoidResult();
        module.SetupVoid("release").SetVoidResult();
        module.SetupVoid("reveal", _ => true).SetVoidResult();
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, edition));

        Assert.Empty(paper.FindAll(".paper-print-panel"));
        Assert.Single(fit.Invocations);
        Assert.Contains("data-fit-summary", paper.Find(".paper-print-source").InnerHtml);
        await paper.Find(".paper-preview-toggle").ClickAsync(new());

        Assert.True(paper.Find("article.paper").HasAttribute("hidden"));
        Assert.Contains("Fits on one Legal sheet", paper.Find(".paper-print-status").TextContent);
        Assert.Contains("choose Legal", paper.Find(".paper-print-panel").TextContent);
        var omissions = paper.Find(".paper-print-omissions").TextContent;
        Assert.Contains("Not in full on the sheet", omissions);
        Assert.Contains("Review the proofs", omissions);
        Assert.Contains("The library will pilot later hours.", omissions);
        Assert.Contains("Handoff", omissions);
        await paper.Find(".paper-print-action").ClickAsync(new());
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "printSheet");

        // Switching layouts measures the same snapshot again; it doesn't rebuild or curate the edition.
        fit.SetResult(new(PaperPrintFit.Overflow, [], [], "The schedule column needs 0.4 in more."));
        await paper.FindAll(".paper-layouts button")[1].ClickAsync(new());
        paper.WaitForAssertion(() => Assert.Contains("can't be printed on one Legal sheet. The schedule column needs 0.4 in more.",
            paper.Find(".paper-print-status").TextContent));
        Assert.Equal(2, fit.Invocations.Count);
        Assert.True(paper.Find(".paper-print-action").HasAttribute("disabled"));
        Assert.Contains("print-page--desk", paper.Find(".paper-print-source").InnerHtml);
        Assert.Same(edition, paper.Instance.Edition);

        fit.SetResult(new(PaperPrintFit.Fits, [], ["mail-0"], null));
        await paper.FindAll(".paper-layouts button")[0].ClickAsync(new());
        paper.WaitForAssertion(() => Assert.False(paper.Find(".paper-print-action").HasAttribute("disabled")));
        Assert.DoesNotContain("whole edition", paper.Find(".paper-print-status").TextContent);
        await paper.Find(".paper-print-omissions .paper-link").ClickAsync(new());
        Assert.Empty(paper.FindAll(".paper-print-panel"));
        Assert.False(paper.Find("article.paper").HasAttribute("hidden"));
        paper.WaitForAssertion(() => Assert.Equal("paper-story-mail-0",
            Assert.Single(module.Invocations, invocation => invocation.Identifier == "reveal").Arguments[0]));
        Assert.NotNull(paper.Find("#paper-story-mail-0"));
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
        page.WaitForAssertion(() => Assert.Equal("Proofs are due before the handoff.", page.Find(".paper-standfirst").TextContent));

        // Act
        clock.Advance(TimeSpan.FromHours(1));

        // Assert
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
        page.WaitForAssertion(() => Assert.Equal(1, clock.ActiveTimers));

        // Act
        await ui.DisposeComponentsAsync();

        // Assert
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
