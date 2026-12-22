using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Pages;
using TayOs.Components.Panes;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Today;
using TayOs.Data;
using TayOs.Mail;
using TayOs.Models;
using TayOs.Services.News;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TodayPaperTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 1, 30, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    private const string TodayModule = "./_content/TayOs.Panes/today.js";

    [Fact]
    public async Task BothLayoutsKeepTheSameEditionAndMarkTheActiveButton()
    {
        var mail = new PaperMailStory(new("office", "Office", "lead", 2, "Sam Rivera", "Review the proofs", Now.AddHours(-3),
            "https://mail.example.com/lead"), "Confirm the proofs before the print run.");
        var subjectOnly = new PaperMailStory(new("office", "Office", "brief", 1, "Alex Kim", "The studio key", Now,
            "javascript:alert('private')"), null);
        var eventRow = new PaperAppointment(new("office", "work", "Work"), Event("Handoff", Now.AddHours(-2)));
        var news = new PaperNewsStory([new("The library will pilot later hours.", ["article"])],
            [new("article", "https://ledger.example.com/library", "Civic Ledger", true, "hash", Now)], false);

        var source = Substitute.For<ITodayPaperSource>();
        source.ReadAsync(Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>()).Returns(
            new TodayPaperEdition(Now, Pacific, null, new([eventRow], []), new([mail, subjectOnly], []), new([news], []), mail));
        var curations = Substitute.For<ITodayPaperCurations>();
        curations.ReadAsync(Arg.Any<CancellationToken>()).Returns(new TodayPaperCurationState(null, null));
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(ChangeTopic.Jobs).Returns(Microsoft.Extensions.FileProviders.NullChangeToken.Singleton);
        await using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton(source).AddSingleton(curations).AddSingleton(Substitute.For<ITodayPaperSchedule>()).AddSingleton(changes)
            .AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        ui.AddAuthorization().SetAuthorized("reader").SetClaims(new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()));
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
            rail => Assert.NotNull(rail.QuerySelector("#paper-agenda")));
        Assert.Single(page.FindAll(".paper h2"), heading => heading.TextContent == "Review the proofs");
        Assert.True(page.Find(".paper-toolbar a").GetAttribute("href")?.EndsWith("?pane=today", StringComparison.Ordinal));

        await page.FindAll(".paper-layouts button")[1].ClickAsync(new());
        Assert.Empty(page.FindAll(".paper-lead"));
        Assert.Equal("paper-agenda", page.Find(".paper-columns--desk section:first-child h2").Id);
        Assert.Equal(["false", "true"], page.FindAll(".paper-layouts button").Select(button => button.GetAttribute("aria-pressed")));
        Assert.Contains("Confirm the proofs", page.Find("#paper-desk-lead").ParentElement!.TextContent);
        Assert.Contains("Subject only", page.Find("#paper-mail").ParentElement!.TextContent);
        Assert.Empty(page.FindAll("[href^='javascript:']"));
        Assert.Equal("Civic Ledger", page.Find("a[href='https://ledger.example.com/library']").TextContent);
        Assert.Contains("feed excerpt", page.Find(".paper-citation").TextContent);

        await page.FindAll(".paper-layouts button")[0].ClickAsync(new());
        Assert.Equal("Review the proofs", page.Find(".paper-lead h2").TextContent);
        Assert.Equal(["true", "false"], page.FindAll(".paper-layouts button").Select(button => button.GetAttribute("aria-pressed")));
        await source.Received(1).ReadAsync(Arg.Is<TimeZoneInfo>(zone => zone.Id == Pacific.Id), null, Arg.Any<CancellationToken>());
        Assert.Contains("Nothing runs until you ask", page.Find(".paper-curation-status").TextContent);
        await curations.DidNotReceiveWithAnyArgs().QueueAsync(default!, default);
    }

    [Fact]
    public async Task SparseEditionDistinguishesEmptyDisabledAndUnavailableSources()
    {
        var edition = new TodayPaperEdition(Now, TimeZoneInfo.Utc, null,
            new([], []),
            new([], [new(PaperSourceState.Disabled, "Mail is disabled.")]),
            new([], [new(PaperSourceState.Failed, "Saved News data could not be loaded.")]), null);
        await using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, edition));

        Assert.Empty(paper.FindAll(".paper-lead, a[href='./?pane=mail']"));
        Assert.Contains("No events today on your selected calendars.", paper.Markup);
        Assert.Contains("Mail is disabled.", paper.Markup);
        Assert.Contains("Saved News data could not be loaded.", paper.Markup);
        Assert.DoesNotContain("No saved stories match", paper.Markup);
    }

    [Fact]
    public async Task SavedSourcesUseTheDeviceDayAndVersionMatchedSummariesEvenWhenNewsIsUnavailable()
    {
        var calendar = Substitute.For<ICalendarPaneSource>();
        calendar.ReadMissingReadAccessAsync(default).Returns([]);
        calendar.ReadAsync(default).Returns(
            [new("office", "Office", new(Now.AddDays(-2), Now.AddDays(2),
                [new("work", "Work", [Event("Today in Pacific", Now.AddHours(-1)), Event("Tomorrow in Pacific", Now.AddHours(10))]),
                    new("excluded", "Excluded", [Event("Not selected", Now)])]), ["excluded"], Now.AddMinutes(-16))]);

        var inbox = Substitute.For<ISavedTodayInbox>();
        var current = new InboxMessageView("office", "approve", "Sam", "Proof approval", Now, false, null,
            MailCategory.Reply, null, null) { ContentVersion = 2 };
        var stale = current with { MessageId = "stale", Subject = "Changed thread" };
        var updated = current with { MessageId = "updated", Subject = "Updated thread", ContentVersion = 3 };
        inbox.ReadNeedsYouAsync(default).Returns(new InboxToday(
            [new("office", "test", "Office", InboxSyncStatus.Succeeded, Now, Now, null)],
            new(InboxGroup.NeedsYou, 3, [current, stale, updated])));
        inbox.ReadBriefingAsync("office", default).Returns(new InboxBriefing(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now,
            [Briefing(current, "Current summary"), Briefing(stale, "Stale summary") with { Stale = true },
                Briefing(updated, "Wrong version") with { ContentVersion = 2 }], [], 0));

        var reader = Substitute.For<INewsGroupedDigestReader>();
        reader.ReadLatestAsync(default).Returns(Task.FromException<NewsGroupedDigest?>(new PersistenceAccessException(new IOException())));
        var jobs = Substitute.For<IJobStateStore>();
        jobs.ReadLatestTerminalStatusesAsync(CalendarJobKinds.SyncCalendar, default).Returns([new("office", WorkItemStatus.Failed)]);
        var features = new FeatureCollection();
        features.Set(Substitute.For<IUserAccounts>());
        var user = Substitute.For<ITayOsUser>();
        user.Features.Returns(features);
        await using var services = new ServiceCollection().AddSingleton(calendar).AddSingleton(inbox).AddSingleton(reader)
            .AddSingleton(Substitute.For<INewsPreferenceSettings>()).AddSharedPaneInputs().BuildServiceProvider();
        var source = new TodayPaperSource(services, new(true, true), user, jobs, services.GetRequiredService<IPaneFailures>(), new FakeTimeProvider(Now), NullLogger<TodayPaperSource>.Instance);

        var edition = await source.ReadAsync(Pacific, null, default);

        Assert.Equal("Today in Pacific", Assert.Single(edition.Agenda.Items).Event.Title);
        Assert.Contains(edition.Agenda.Notices, notice => notice.State == PaperSourceState.Stale);
        Assert.Contains(edition.Agenda.Notices, notice => notice.State == PaperSourceState.Failed);
        Assert.Equal(["Current summary", null, null], edition.Mail.Items.Select(story => story.SavedSummary));
        Assert.Same(edition.Mail.Items[0], edition.Lead);
        Assert.Contains(edition.Mail.Notices, notice => notice.State == PaperSourceState.Stale);
        Assert.Equal(PaperSourceState.Failed, Assert.Single(edition.News.Notices).State);
    }

    [Fact]
    public void CurationOrdersPicksByPriorityAndKeepsOnlyKnownReferences()
    {
        var candidates = TodayPaperCurationJobHandler.Candidates(CurationEdition(out _, out _));

        var selection = TodayPaperCurationJobHandler.Validate("""
            {"lead":"m1","layout":"deskEdition","standfirst":"Proofs are due before the 9 AM handoff.",
             "standfirstIds":["m1","e1"],
             "stories":[{"id":"n1","priority":3,"fullText":false},{"id":"m1","priority":1,"fullText":true},
                        {"id":"e1","priority":2,"fullText":false}]}
            """, candidates);

        Assert.Equal(["m1", "e1", "n1"], selection.Stories.Select(pick => pick.Id));
        Assert.Equal(PaperLayout.DeskEdition, selection.Layout);
        Assert.Equal("m1", selection.Lead);
        Assert.True(selection.Stories[0].FullText);
    }

    [Theory]
    [InlineData("""{"lead":"m1","layout":"frontPage","standfirst":"Due today.","standfirstIds":["m1"],"stories":[{"id":"m9","priority":1,"fullText":false}]}""")]
    [InlineData("""{"lead":"m1","layout":"frontPage","standfirst":"Due today.","standfirstIds":["m1"],"stories":[{"id":"office:other-owner","priority":1,"fullText":false}]}""")]
    [InlineData("""{"lead":"n1","layout":"frontPage","standfirst":"Due today.","standfirstIds":["m1"],"stories":[{"id":"m1","priority":1,"fullText":false}]}""")]
    [InlineData("""{"lead":"n1","layout":"frontPage","standfirst":"Hours change.","standfirstIds":["n1"],"stories":[{"id":"n1","priority":1,"fullText":true}]}""")]
    [InlineData("""{"lead":"m1","layout":"frontPage","standfirst":"Due today.","standfirstIds":["m1"],"stories":[{"id":"m1","priority":1,"fullText":false},{"id":"m1","priority":2,"fullText":false}]}""")]
    [InlineData("""{"lead":"m1","layout":"frontPage","standfirst":"See https://evil.example.com now.","standfirstIds":["m1"],"stories":[{"id":"m1","priority":1,"fullText":false}]}""")]
    [InlineData("""{"lead":"m1","layout":"frontPage","standfirst":"Due today.","standfirstIds":["n1"],"stories":[{"id":"m1","priority":1,"fullText":false}]}""")]
    [InlineData("""{"lead":"m1","layout":"tabloid","standfirst":"Due today.","standfirstIds":["m1"],"stories":[{"id":"m1","priority":1,"fullText":false}]}""")]
    [InlineData("""{"lead":"m1","layout":"frontPage","standfirst":"Due today.","standfirstIds":["m1"],"stories":[{"id":"m1","priority":4,"fullText":false}]}""")]
    [InlineData("""<p>Proofs</p>""")]
    public void CurationRejectsInvalidUnknownAndForeignReferences(string reply)
    {
        var candidates = TodayPaperCurationJobHandler.Candidates(CurationEdition(out _, out _));

        var failure = Assert.Throws<JobFailedException>(() => TodayPaperCurationJobHandler.Validate(reply, candidates));
        Assert.Equal("invalid_ai_output", failure.ErrorCode);
    }

    [Fact]
    public async Task CurationLoadsOnlyCurrentNominatedMessagesAndSavesARebuildableSnapshot()
    {
        var edition = CurationEdition(out var proofs, out var invoice);
        var curation = new CurationHost(edition, """
            {"lead":"m1","layout":"frontPage","standfirst":"Proofs are due before the handoff.","standfirstIds":["m1"],
             "stories":[{"id":"m1","priority":1,"fullText":true},{"id":"m2","priority":2,"fullText":true}]}
            """, current: [proofs]);
        curation.Bodies.ReadBodyAsync("proofs", Arg.Any<ProviderRequestCheck>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await call.Arg<ProviderRequestCheck>()(default);
                return new ConversationMessage("proofs", Now, "sam@example.com", "Review the proofs", "Line one\n<b>Line two</b>\n");
            });

        var outcome = await curation.RunAsync();

        var json = System.Text.Json.JsonSerializer.Serialize(outcome.Result);
        var saved = System.Text.Json.JsonSerializer.Deserialize<JobResult>(json)!.GetSection<TodayPaperSnapshot>(TodayPaperSnapshot.SectionName)!;
        var curated = saved.ToEdition();
        Assert.Equal(Pacific.Id, curated.Zone.Id);
        Assert.Equal(PaperLayout.FrontPage, curated.Curation!.Layout);
        Assert.Equal(["Review the proofs", "Invoice"], curated.Mail.Items.Select(story => story.Facts.Subject));
        Assert.Same(curated.Mail.Items[0], curated.Lead);
        Assert.Equal(new PaperFullText(PaperFullTextState.Loaded, "Line one\n<b>Line two</b>"), curated.Mail.Items[0].FullText);
        Assert.Equal(PaperFullTextState.Unavailable, curated.Mail.Items[1].FullText!.State);
        Assert.Empty(curated.News.Items);
        Assert.Single(curated.Agenda.Items);
        Assert.Equal(edition.Agenda.Items[0].Event.Start, curated.Agenda.Items[0].Event.Start);
        await curation.Bodies.DidNotReceive().ReadBodyAsync(invoice.Facts.MessageId, Arg.Any<ProviderRequestCheck>(), Arg.Any<CancellationToken>());
        Assert.True(Assert.Single(curation.Agents.Requests).Request.DiscardSessionFiles);
        var prompt = Assert.Single(Assert.Single(curation.Agent.Runs)).Text;
        Assert.DoesNotContain("Line one", prompt);
        Assert.Contains("Confirm the proofs", prompt);
    }

    [Fact]
    public async Task CurationLabelsProviderFailuresAndFailsVisiblyOnInvalidModelOutput()
    {
        var edition = CurationEdition(out var proofs, out _);
        var curation = new CurationHost(edition, """
            {"lead":"m1","layout":"frontPage","standfirst":"Proofs are due.","standfirstIds":["m1"],
             "stories":[{"id":"m1","priority":1,"fullText":true}]}
            """, current: [proofs]);
        curation.Bodies.ReadBodyAsync(default!, default!, default).ReturnsForAnyArgs<ConversationMessage>(
            _ => throw new TayOs.Accounts.AccountProviderException(TayOs.Accounts.AccountProviderFailure.Incomplete));

        var outcome = await curation.RunAsync();
        var story = Assert.Single(outcome.Result.GetSection<TodayPaperSnapshot>(TodayPaperSnapshot.SectionName)!.Mail.Items);
        Assert.Equal(new PaperFullText(PaperFullTextState.Unavailable, "The mail provider couldn't return the full message."), story.FullText);

        var invalid = new CurationHost(edition, """{"lead":"x","layout":"frontPage","standfirst":"","standfirstIds":[],"stories":[]}""", [proofs]);
        var failure = await Assert.ThrowsAsync<JobFailedException>(invalid.RunAsync);
        Assert.Equal("invalid_ai_output", failure.ErrorCode);
    }

    [Fact]
    public async Task CurationSendsNothingWhenMailboxAccessIsRevokedBeforeDispatch()
    {
        var edition = CurationEdition(out var proofs, out _);
        var curation = new CurationHost(edition, "{}", current: [proofs]);
        var readable = await curation.Inbox.ReadNeedsYouAsync(default);
        curation.Inbox.ReadNeedsYouAsync(Arg.Any<CancellationToken>()).Returns(readable,
            readable with { Mailboxes = [readable.Mailboxes[0] with { CanReadMail = false }] });

        var failure = await Assert.ThrowsAsync<JobFailedException>(curation.RunAsync);

        Assert.Equal("today_paper_access_changed", failure.ErrorCode);
        Assert.Empty(curation.Agent.Runs);
    }

    [Fact]
    public async Task PageShowsTheCuratedEditionWithoutOverridingTheReadersLayoutAndKeepsItWhenCurationFails()
    {
        var baseline = CurationEdition(out var proofs, out _);
        var snapshot = new TodayPaperSnapshot(Now, Pacific.Id, null, baseline.Agenda,
            new([proofs with { FullText = new(PaperFullTextState.Loaded, "<script>alert(1)</script>\nSee you at nine.") }], []),
            new([], []), new(PaperSectionKind.Mail, 0), new(Now, "Proofs are due before the handoff.", PaperLayout.DeskEdition));
        var source = Substitute.For<ITodayPaperSource>();
        source.ReadAsync(Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>()).Returns(baseline);
        var curations = Substitute.For<ITodayPaperCurations>();
        curations.ReadAsync(Arg.Any<CancellationToken>()).Returns(
            new TodayPaperCurationState(snapshot, new(WorkItemStatus.Completed, "Done", Now)),
            new TodayPaperCurationState(snapshot, new(WorkItemStatus.Failed, "Copilot is unavailable.", Now)));
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(ChangeTopic.Jobs).Returns(Microsoft.Extensions.FileProviders.NullChangeToken.Singleton);
        await using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton(source).AddSingleton(curations).AddSingleton(Substitute.For<ITodayPaperSchedule>()).AddSingleton(changes)
            .AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        ui.AddAuthorization().SetAuthorized("reader").SetClaims(new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()));
        ui.JSInterop.SetupModule(TodayModule).Setup<string>("getTimeZone").SetResult(Pacific.Id);

        var page = ui.Render<TodayPaperPage>();
        page.WaitForAssertion(() => Assert.Equal("Proofs are due before the handoff.", page.Find(".paper-standfirst").TextContent));
        Assert.Equal(["false", "true"], page.FindAll(".paper-layouts button").Select(button => button.GetAttribute("aria-pressed")));
        Assert.Equal("<script>alert(1)</script>\nSee you at nine.", page.Find(".paper-full-text").TextContent);
        Assert.Empty(page.FindAll(".paper-full-text script"));
        Assert.Contains("Copilot didn't choose any feed stories", page.Markup);
        await source.Received(1).ReadAsync(Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>());

        await page.FindAll(".paper-layouts button")[0].ClickAsync(new());
        await page.Find(".paper-curation button").ClickAsync(new());
        await curations.Received(1).QueueAsync(Arg.Is<TimeZoneInfo>(zone => zone.Id == Pacific.Id), Arg.Any<CancellationToken>());
        page.WaitForAssertion(() => Assert.Contains("Copilot couldn't curate this edition: Copilot is unavailable. Showing the last curated edition.",
            page.Find(".paper-curation-status").TextContent));
        Assert.Equal(["true", "false"], page.FindAll(".paper-layouts button").Select(button => button.GetAttribute("aria-pressed")));
        Assert.Equal("Proofs are due before the handoff.", page.Find(".paper-standfirst").TextContent);
        await source.Received(1).ReadAsync(Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CuratingAfterMidnightRefreshesTheDayAndStatusRecoversAfterAReadFailure()
    {
        var yesterday = CurationEdition(out var proofs, out _);
        var today = yesterday with { PreparedAt = Now.AddDays(1) };
        var snapshot = new TodayPaperSnapshot(today.PreparedAt, Pacific.Id, null, today.Agenda, today.Mail, new([], []),
            new(PaperSectionKind.Mail, 0), new(today.PreparedAt, "Proofs are due today.", PaperLayout.FrontPage));
        var source = Substitute.For<ITodayPaperSource>();
        source.ReadAsync(Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>()).Returns(yesterday, today);
        var curations = Substitute.For<ITodayPaperCurations>();
        curations.ReadAsync(Arg.Any<CancellationToken>()).Returns(
            _ => throw new PersistenceAccessException(new IOException()),
            _ => Task.FromResult(new TodayPaperCurationState(snapshot, new(WorkItemStatus.Completed, "Done", today.PreparedAt))));
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(ChangeTopic.Jobs).Returns(Microsoft.Extensions.FileProviders.NullChangeToken.Singleton);
        var clock = new FakeTimeProvider(Now);
        await using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton(source).AddSingleton(curations).AddSingleton(Substitute.For<ITodayPaperSchedule>()).AddSingleton(changes).AddSingleton<TimeProvider>(clock);
        ui.AddAuthorization().SetAuthorized("reader").SetClaims(new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()));
        ui.JSInterop.SetupModule(TodayModule).Setup<string>("getTimeZone").SetResult(Pacific.Id);

        var page = ui.Render<TodayPaperPage>();
        page.WaitForAssertion(() => Assert.Contains("couldn't be loaded", page.Find(".paper-curation-status").TextContent));
        Assert.Empty(page.FindAll(".paper-standfirst"));

        clock.Advance(TimeSpan.FromDays(1));
        await page.Find(".paper-curation button").ClickAsync(new());

        page.WaitForAssertion(() => Assert.Equal("Curated by Copilot.", page.Find(".paper-curation-status").TextContent));
        Assert.Equal("Proofs are due today.", page.Find(".paper-standfirst").TextContent);
        await source.Received(2).ReadAsync(Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnEnabledDailyScheduleReplacesTheOnDemandCopyAndSavingKeepsTheChosenTimeAndZone()
    {
        var source = Substitute.For<ITodayPaperSource>();
        source.ReadAsync(Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>()).Returns(CurationEdition(out _, out _));
        var curations = Substitute.For<ITodayPaperCurations>();
        curations.ReadAsync(Arg.Any<CancellationToken>()).Returns(new TodayPaperCurationState(null, null));
        var schedule = Substitute.For<ITodayPaperSchedule>();
        schedule.ReadAsync(Arg.Any<CancellationToken>()).Returns((TodayPaperScheduleSettings?)null);
        var next = new DateTimeOffset(2026, 12, 22, 14, 30, 0, TimeSpan.Zero);
        schedule.SaveAsync(true, new TimeOnly(6, 30), Pacific.Id, Arg.Any<CancellationToken>())
            .Returns(new TodayPaperScheduleSettings(true, new(6, 30), Pacific.Id, next, null));
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(ChangeTopic.Jobs).Returns(Microsoft.Extensions.FileProviders.NullChangeToken.Singleton);
        await using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton(source).AddSingleton(curations).AddSingleton(schedule).AddSingleton(changes)
            .AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        ui.AddAuthorization().SetAuthorized("reader").SetClaims(new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()));
        ui.JSInterop.SetupModule(TodayModule).Setup<string>("getTimeZone").SetResult(Pacific.Id);

        var page = ui.Render<TodayPaperPage>();
        page.WaitForAssertion(() => Assert.Equal("Daily curation is off.", page.Find(".paper-schedule-status").TextContent));
        Assert.Contains("Nothing runs until you ask", page.Find(".paper-curation-status").TextContent);
        Assert.Equal(Pacific.Id, page.Find(".paper-schedule select").GetAttribute("value"));

        await page.Find(".paper-schedule input[type=checkbox]").ChangeAsync(new() { Value = true });
        await page.Find(".paper-schedule input[type=time]").ChangeAsync(new() { Value = "06:30" });
        await page.Find(".paper-schedule button").ClickAsync(new());

        await schedule.Received(1).SaveAsync(true, new TimeOnly(6, 30), Pacific.Id, Arg.Any<CancellationToken>());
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
        var snapshot = new TodayPaperSnapshot(today.PreparedAt, Pacific.Id, null, today.Agenda, today.Mail, new([], []),
            new(PaperSectionKind.Mail, 0), new(today.PreparedAt, "Proofs are due today.", PaperLayout.FrontPage));
        var source = Substitute.For<ITodayPaperSource>();
        source.ReadAsync(Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>()).Returns(yesterday, today);
        var curations = Substitute.For<ITodayPaperCurations>();
        curations.ReadAsync(Arg.Any<CancellationToken>()).Returns(new TodayPaperCurationState(null, null),
            new TodayPaperCurationState(snapshot, new(WorkItemStatus.Completed, "Done", today.PreparedAt)));
        var due = Now.AddMinutes(-1);
        var tomorrow = Now.AddDays(1);
        var schedule = Substitute.For<ITodayPaperSchedule>();
        schedule.ReadAsync(Arg.Any<CancellationToken>()).Returns(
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
        await using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton(source).AddSingleton(curations).AddSingleton(schedule).AddSingleton(changes)
            .AddSingleton<TimeProvider>(clock);
        ui.AddAuthorization().SetAuthorized("reader").SetClaims(new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()));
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
        await source.Received(2).ReadAsync(Arg.Any<TimeZoneInfo>(), null, Arg.Any<CancellationToken>());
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
        var unavailable = baseline with { Mail = new([story], []), Lead = story };
        await using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var paper = ui.Render<TodayPaper>(parameters => parameters.Add(view => view.Edition, unavailable));

        Assert.Contains("Full message unavailable", paper.Find(".paper-lead").TextContent);
        Assert.Contains("Saved briefing summary · Not the full message", paper.Find(".paper-lead").TextContent);
        Assert.NotNull(paper.Find(".paper-lead a[href='./?pane=mail']"));
        Assert.Empty(paper.FindAll(".paper-full-text, .paper-standfirst"));
    }

    [Fact]
    public async Task LegalPreviewShowsTheMeasuredOmissionsAndRefitsTheSameEditionWhenTheLayoutChanges()
    {
        var baseline = CurationEdition(out var proofs, out _);
        var edition = baseline with
        {
            Mail = new([proofs with { FullText = new(PaperFullTextState.Loaded, "Line one") }, baseline.Mail.Items[1]], []),
        };
        edition = edition with { Lead = edition.Mail.Items[0] };
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule("./_content/TayOs.Panes/today-paper.js");
        var fit = module.Setup<PaperPrintFit?>("fit", _ => true);
        fit.SetResult(new(PaperPrintFit.Fits, ["news-0"], ["mail-0"], null) { Details = ["agenda-detail-0"] });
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

    private static TodayPaperEdition CurationEdition(out PaperMailStory proofs, out PaperMailStory invoice)
    {
        proofs = new PaperMailStory(new("office", "Office", "proofs", 2, "Sam Rivera", "Review the proofs", Now.AddHours(-3),
            "https://mail.example.com/proofs"), "Confirm the proofs before the print run.");
        invoice = new PaperMailStory(new("office", "Office", "invoice", 1, "Billing", "Invoice", Now.AddHours(-4), null), null);
        var appointment = new PaperAppointment(new("office", "work", "Work"), Event("Handoff", Now.AddHours(1)));
        var news = new PaperNewsStory([new("The library will pilot later hours.", ["article"])],
            [new("article", "https://ledger.example.com/library", "Civic Ledger", false, "hash", Now)], false);
        return new(Now, Pacific, null, new([appointment], []), new([proofs, invoice], []), new([news], []), proofs);
    }

    private sealed class CurationHost
    {
        private readonly TodayPaperCurationJobHandler _handler;
        private readonly ITayOsUser _user;
        private readonly Guid _owner = Guid.NewGuid();

        public CurationHost(TodayPaperEdition edition, string reply, PaperMailStory[] current)
        {
            var source = Substitute.For<ITodayPaperSource>();
            source.ReadAsync(Arg.Any<TimeZoneInfo>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(edition);
            Agent = new FakeAIAgent(reply);
            Agents = new FakeAgentFactory(Agent);
            var chat = new CopilotChatClient(Agents, Microsoft.Extensions.Options.Options.Create(new CopilotOptions()), TimeProvider.System,
                new TayOs.Tests.Infrastructure.TestCurrentUser(_owner));
            Inbox.ReadNeedsYouAsync(Arg.Any<CancellationToken>()).Returns(new InboxToday(
                [new("office", "test", "Office", InboxSyncStatus.Succeeded, Now, Now, null)],
                new(InboxGroup.NeedsYou, current.Length, current.Select(story => new InboxMessageView(story.Facts.MailboxAlias,
                    story.Facts.MessageId, story.Facts.Sender, story.Facts.Subject, story.Facts.ReceivedAt, false, null,
                    MailCategory.Reply, null, null) { ContentVersion = story.Facts.ContentVersion }).ToArray())));
            var calendar = Substitute.For<ICalendarPaneSource>();
            calendar.ReadMissingReadAccessAsync(Arg.Any<CancellationToken>()).Returns([]);
            calendar.ReadAsync(Arg.Any<CancellationToken>()).Returns([new("office", "Office", null, [], Now)]);
            var accountFeatures = new FeatureCollection();
            accountFeatures.Set(Bodies);
            var account = Substitute.For<IConnectedAccount>();
            account.Features.Returns(accountFeatures);
            var accounts = Substitute.For<IUserAccounts>();
            accounts.GetAsync("office", Arg.Any<CancellationToken>()).Returns(account);
            var userFeatures = new FeatureCollection();
            userFeatures.Set(accounts);
            _user = Substitute.For<ITayOsUser>();
            _user.Id.Returns(_owner);
            _user.Features.Returns(userFeatures);
            var services = new ServiceCollection().AddSingleton(Inbox).AddSingleton(calendar).BuildServiceProvider();
            _handler = new(source, chat, services, new(true, true), new FakeTimeProvider(Now));
        }

        public ISavedTodayInbox Inbox { get; } = Substitute.For<ISavedTodayInbox>();
        public IMessageBodyFeature Bodies { get; } = Substitute.For<IMessageBodyFeature>();
        public FakeAIAgent Agent { get; }
        public FakeAgentFactory Agents { get; }

        public Task<JobOutcome> RunAsync() => _handler.RunAsync(new(Pacific.Id),
            MailJobHost.Execution(_owner, TodayPaperJobKinds.CurateTodayPaper, alias: null, _user), default);
    }

    private static CalendarEvent Event(string title, DateTimeOffset start) =>
        new(title, null, title, start, start.AddMinutes(45), null, null, "busy", "accepted", false);

    private static BriefingMessage Briefing(InboxMessageView message, string summary) => new(message.MessageId, message.ContentVersion,
        message.Sender, message.Subject, BriefingSection.NeedsYou, BriefingSection.NeedsYou, summary, "", [], false);
}
