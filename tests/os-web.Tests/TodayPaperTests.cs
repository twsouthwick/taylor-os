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
using TayOs.Models;
using TayOs.Services;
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
        await using var ui = new BunitContext();
        ui.Services.AddSingleton(source);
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
    }

    [Fact]
    public async Task SparseEditionDistinguishesEmptyDisabledAndUnavailableSources()
    {
        var edition = new TodayPaperEdition(Now, TimeZoneInfo.Utc, null,
            new([], []),
            new([], [new(PaperSourceState.Disabled, "Mail is disabled.")]),
            new([], [new(PaperSourceState.Failed, "Saved News data could not be loaded.")]), null);
        await using var ui = new BunitContext();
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
        var queue = Substitute.For<IJobQueue>();
        queue.ListAsync(default).Returns([new JobSnapshot
        {
            ConnectionAlias = "office", Kind = CalendarJobKinds.SyncCalendar, Status = WorkItemStatus.Failed, UpdatedAt = Now,
        }]);
        var features = new FeatureCollection();
        features.Set(Substitute.For<IUserAccounts>());
        var user = Substitute.For<ITayOsUser>();
        user.Features.Returns(features);
        await using var services = new ServiceCollection().AddSingleton(calendar).AddSingleton(inbox).AddSharedPaneInputs().BuildServiceProvider();
        var source = new TodayPaperSource(services, new(true, true), user, reader, Substitute.For<INewsPreferenceSettings>(),
            queue, services.GetRequiredService<IPaneFailures>(), new FakeTimeProvider(Now), NullLogger<TodayPaperSource>.Instance);

        var edition = await source.ReadAsync(Pacific, null, default);

        Assert.Equal("Today in Pacific", Assert.Single(edition.Agenda.Items).Event.Title);
        Assert.Contains(edition.Agenda.Notices, notice => notice.State == PaperSourceState.Stale);
        Assert.Contains(edition.Agenda.Notices, notice => notice.State == PaperSourceState.Failed);
        Assert.Equal(["Current summary", null, null], edition.Mail.Items.Select(story => story.SavedSummary));
        Assert.Same(edition.Mail.Items[0], edition.Lead);
        Assert.Contains(edition.Mail.Notices, notice => notice.State == PaperSourceState.Stale);
        Assert.Equal(PaperSourceState.Failed, Assert.Single(edition.News.Notices).State);
    }

    private static CalendarEvent Event(string title, DateTimeOffset start) =>
        new(title, null, title, start, start.AddMinutes(45), null, null, "busy", "accepted", false);

    private static BriefingMessage Briefing(InboxMessageView message, string summary) => new(message.MessageId, message.ContentVersion,
        message.Sender, message.Subject, BriefingSection.NeedsYou, BriefingSection.NeedsYou, summary, "", [], false);
}
