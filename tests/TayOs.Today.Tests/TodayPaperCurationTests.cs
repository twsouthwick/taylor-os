using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.News;
using TayOs.Papers;
using TayOs.Calendar;
using TayOs.Mail;
using TayOs.Services.News;
using TayOs.Services.Weather;
using TayOs.Tasks;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TodayPaperCurationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 1, 30, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [Fact]
    public async Task SavedSourcesUseTheDeviceDayAndVersionMatchedSummariesEvenWhenNewsIsUnavailable()
    {
        var calendar = Substitute.For<ICalendarAgenda>();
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
        var host = Host.CreateApplicationBuilder();
        host.Services.AddSingleton(calendar).AddSingleton(inbox).AddSingleton(reader)
            .AddSingleton(Substitute.For<INewsPreferenceSettings>());
        host.TayOs.AddCalendar().AddMail().AddNews();
        await using var services = BuildSourceServices(host, jobs);

        var edition = await ReadAsync(services);

        Assert.Equal("Today in Pacific", Assert.Single(edition.Agenda.Items).Event.Title);
        Assert.Contains(edition.Agenda.Notices, notice => notice.State == PaperSourceState.Stale);
        Assert.Contains(edition.Agenda.Notices, notice => notice.State == PaperSourceState.Failed);
        Assert.Equal(["Current summary", null, null], edition.Correspondence.Items.Select(story => story.SavedSummary));
        Assert.Same(edition.Correspondence.Items[0], edition.Lead);
        Assert.Contains(edition.Correspondence.Notices, notice => notice.State == PaperSourceState.Stale);
        Assert.Equal(PaperSourceState.Failed, Assert.Single(edition.Reports.Notices).State);
    }

    [Fact]
    public async Task SourcesFromModulesThatArentInstalledAreDisabledAndCalendarAccessGapsComeFromTheHost()
    {
        var calendar = Substitute.For<ICalendarAgenda>();
        calendar.ReadAsync(default).Returns([]);
        var gaps = Substitute.For<IConnectedAccountAccessGaps>();
        gaps.ReadMissingAsync(ConnectedAccountAccess.CalendarRead, default)
            .Returns([new ConnectedAccountAccessGap("mail-only", "Mail only", ConnectedAccountAccess.CalendarRead)]);
        await using var none = new ServiceCollection().BuildServiceProvider();
        var host = Host.CreateApplicationBuilder();
        host.Services.AddSingleton(calendar).AddSingleton(gaps);
        host.TayOs.AddCalendar();
        await using var calendarOnly = BuildSourceServices(host);

        var empty = await ReadAsync(none);
        var agenda = await ReadAsync(calendarOnly);

        Assert.Equal(PaperSourceState.Disabled, Assert.Single(empty.Agenda.Notices).State);
        Assert.Equal(PaperSourceState.Disabled, Assert.Single(empty.Correspondence.Notices).State);
        Assert.Equal(PaperSourceState.Disabled, Assert.Single(empty.Reports.Notices).State);
        Assert.Equal(new PaperSourceNotice(PaperSourceState.Disabled, "Weather is disabled."), Assert.Single(empty.Weather.Notices));
        Assert.Null(empty.Lead);
        Assert.Equal(new PaperSourceNotice(PaperSourceState.Missing, "Calendar access is missing for Mail only."),
            Assert.Single(agenda.Agenda.Notices));
        Assert.Equal(PaperSourceState.Disabled, Assert.Single(agenda.Correspondence.Notices).State);
    }

    [Fact]
    public async Task WeatherIsTheDefaultPlacesForecastForTheDeviceDayAndAFailedForecastLeavesANotice()
    {
        var daily = Substitute.For<IDailyWeather>();
        daily.ReadAsync(new DateOnly(2026, 12, 21), default).Returns(Forecast);
        var noPlace = Substitute.For<IDailyWeather>();
        var failing = Substitute.For<IDailyWeather>();
        failing.ReadAsync(default, default).ReturnsForAnyArgs<DailyWeather?>(_ => throw new DailyWeatherUnavailableException());

        await using var services = new ServiceCollection().BuildServiceProvider();
        var source = Source(services);
        Task<TodayPaperEdition> ReadWith(IDailyWeather weather)
        {
            var features = new FeatureCollection();
            features.Set(weather);
            return source.ReadAsync(UserWith(features), Pacific, null, default);
        }

        var forecast = await ReadWith(daily);
        var missing = await ReadWith(noPlace);
        var failed = await ReadWith(failing);

        Assert.Same(Forecast, Assert.Single(forecast.Weather.Items));
        Assert.Empty(forecast.Weather.Notices);
        Assert.Null(forecast.Lead);
        Assert.Equal(new PaperSourceNotice(PaperSourceState.Missing, "No default weather place is saved."), Assert.Single(missing.Weather.Notices));
        Assert.Empty(failed.Weather.Items);
        Assert.Equal(new PaperSourceNotice(PaperSourceState.Failed, "The weather forecast could not be loaded."), Assert.Single(failed.Weather.Notices));
        Assert.Equal(PaperSourceState.Disabled, Assert.Single(failed.Correspondence.Notices).State);
    }

    [Fact]
    public void CurationOrdersPicksByPriorityAndKeepsOnlyKnownReferences()
    {
        using var services = CandidateServices();
        var candidates = Candidates(services);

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
        using var services = CandidateServices();
        var candidates = Candidates(services);

        var failure = Assert.Throws<JobFailedException>(() => TodayPaperCurationJobHandler.Validate(reply, candidates));
        Assert.Equal("invalid_ai_output", failure.ErrorCode);
    }

    [Theory]
    [InlineData(1, "Saved email")]
    [InlineData(2, "Saved report")]
    public void ReadsLegacyStoryShapesAndNumericLeadWithoutContributors(int section, string title)
    {
        var result = JsonSerializer.Deserialize<JobResult>($$$"""
            {"todayPaper":{
              "PreparedAt":"2026-12-22T01:30:00Z","ZoneId":"UTC","ZoneNotice":null,
              "Agenda":{"Items":[],"Notices":[]},
              "Mail":{"Items":[{
                "Facts":{"MailboxAlias":"office","MailboxName":"Office","MessageId":"id","ContentVersion":2,
                  "Sender":"Sam","Subject":"Saved email","ReceivedAt":"2026-12-21T20:00:00Z","WebLink":null},
                "SavedSummary":"Saved summary","FullText":{"State":0,"Text":"Saved body"}}],"Notices":[]},
              "News":{"Items":[{"Statements":[{"Text":"Saved report","ArticleIds":["article"]}],
                "Sources":[{"Id":"article","Url":"https://example.com/report","Publisher":"Ledger","ExcerptOnly":true,
                  "ContentHash":"hash","RetrievedAtUtc":"2026-12-21T20:00:00Z"}],"ConflictingReports":false}],"Notices":[]},
              "Lead":{"Section":{{{section}}},"Index":0},
              "Curation":{"CuratedAt":"2026-12-22T01:40:00Z","Standfirst":"Saved edition","Layout":1}
            }}
            """);

        var edition = TodayPaperSnapshot.ReadEdition(result)!;
        var correspondence = Assert.Single(edition.Correspondence.Items);
        var report = Assert.Single(edition.Reports.Items);
        Assert.Equal("Saved body", correspondence.FullText!.Text);
        Assert.Equal("Ledger", Assert.Single(report.Sources).Publisher);
        Assert.Equal(PaperLayout.DeskEdition, edition.Curation!.Layout);
        Assert.Equal(title, edition.Lead switch
        {
            PaperCorrespondence story => story.Facts.Subject,
            PaperReport story => Assert.Single(story.Statements).Text,
            _ => null,
        });
    }

    [Fact]
    public void ReadsPaneIdsFromSectionLinksInEditionsSavedBeforeCanonicalPaths()
    {
        var result = JsonSerializer.Deserialize<JobResult>("""
            {"todayPaper":{
              "PreparedAt":"2026-12-22T01:30:00Z","ZoneId":"UTC","ZoneNotice":null,"Lead":null,
              "Curation":{"CuratedAt":"2026-12-22T01:40:00Z","Standfirst":"Saved edition","Layout":0},
              "Sections":[{"Descriptor":{"Id":"agenda","Label":"Calendar","Order":10,"Presentation":1,"KeepAll":true,
                "Display":{"Heading":"Today at a glance","Kicker":"On the calendar","LeadLabel":"Calendar","Empty":"None.",
                  "Link":"./?pane=calendar","LinkLabel":"Open Calendar"}},
                "Content":{"Items":[],"Notices":[]}}]
            }}
            """);

        var section = Assert.Single(TodayPaperSnapshot.ReadEdition(result)!.Sections);
        Assert.Equal("calendar", section.Descriptor.Display!.PaneId);
    }

    [Fact]
    public async Task CurationLoadsOnlyCurrentNominatedMessagesAndSavesARebuildableSnapshot()
    {
        var edition = CurationEdition(out var proofs, out var invoice) with { Weather = new([Forecast], []) };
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
        Assert.Equal(["Review the proofs", "Invoice"], curated.Correspondence.Items.Select(story => story.Facts.Subject));
        Assert.Same(curated.Correspondence.Items[0], curated.Lead);
        Assert.Equal(new PaperFullText(PaperFullTextState.Loaded, "Line one\n<b>Line two</b>"), curated.Correspondence.Items[0].FullText);
        Assert.Equal(PaperFullTextState.Unavailable, curated.Correspondence.Items[1].FullText!.State);
        Assert.Empty(curated.Reports.Items);
        Assert.Single(curated.Agenda.Items);
        Assert.Equal(edition.Agenda.Items[0].Event.Start, curated.Agenda.Items[0].Event.Start);
        Assert.Equal(Forecast, Assert.Single(curated.Weather.Items));
        await curation.Bodies.DidNotReceive().ReadBodyAsync(invoice.Facts.MessageId, Arg.Any<ProviderRequestCheck>(), Arg.Any<CancellationToken>());
        var (prompt, options) = Assert.Single(curation.Chat.Sent);
        Assert.Equal(true, options.AdditionalProperties![AiChatOptions.DiscardSessionFiles]);
        Assert.DoesNotContain("Line one", prompt);
        Assert.Contains("Confirm the proofs", prompt);
    }

    [Fact]
    public void APreviouslySavedEditionStillReadsItsForecastWhenTheSnapshotIncludesCredit()
    {
        using var snapshot = System.Text.Json.JsonDocument.Parse("""
            {
              "PreparedAt": "2026-12-21T16:00:00Z", "ZoneId": "America/Los_Angeles", "Sections": [],
              "Weather": {
                "Items": [{
                  "Place": "Home", "Date": "2026-12-21", "High": 54, "Low": 41, "PrecipitationChance": 40,
                  "Fahrenheit": true, "RetrievedAt": "2026-12-21T15:55:00Z",
                  "Credit": {"Source": "Open-Meteo.com", "SourceUrl": "https://open-meteo.com/", "Licence": "CC BY 4.0",
                             "LicenceUrl": "https://creativecommons.org/licenses/by/4.0/"}
                }],
                "Notices": []
              }
            }
            """);
        var result = new JobResult([], [], 1, 0)
        {
            Sections = new() { [TodayPaperSnapshot.SectionName] = snapshot.RootElement },
        };

        var edition = TodayPaperSnapshot.ReadEdition(result);
        Assert.NotNull(edition);
        Assert.Equal(new DailyWeather("Home", new(2026, 12, 21), 54, 41, 40, true, edition.PreparedAt.AddMinutes(-5)),
            Assert.Single(edition.Weather.Items));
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
            _ => throw new AccountProviderException(AccountProviderFailure.Incomplete));

        var outcome = await curation.RunAsync();
        var story = Assert.Single(TodayPaperSnapshot.ReadEdition(outcome.Result)!.Correspondence.Items);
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
        Assert.Empty(curation.Chat.Sent);
    }

    [Fact]
    public async Task CurationFailsWhenTheMailModuleIsntInstalledForMailCandidates()
    {
        var edition = CurationEdition(out _, out _);
        var curation = new CurationHost(edition, "{}", current: [], mail: false);

        var failure = await Assert.ThrowsAsync<JobFailedException>(curation.RunAsync);

        Assert.Equal("today_paper_access_changed", failure.ErrorCode);
        Assert.Empty(curation.Chat.Sent);
    }

    [Fact]
    public async Task CurationRechecksRetainedStoriesEvenWhenTheirSectionSentNoCandidates()
    {
        var baseline = CurationEdition(out var proofs, out _);
        var retained = new PaperArticle("Unnominated story", "This text is kept only in the edition.");
        var descriptor = new PaperSectionDescriptor("retained-test", "Retained", 40, KeepAll: true);
        var owner = Substitute.For<ITodayPaperContributor>();
        owner.Section.Returns(descriptor);
        owner.Candidates(Arg.Any<PaperSection<PaperStory>>(), Arg.Any<PaperReadContext>()).Returns([]);
        owner.HasAccessAsync(Arg.Any<IReadOnlyList<PaperStory>>(), Arg.Any<CancellationToken>()).Returns(false);
        var edition = baseline with { Sections = [.. baseline.Sections, new(descriptor, new([retained], []))] };
        var curation = new CurationHost(edition, """
            {"lead":"m1","layout":"frontPage","standfirst":"Proofs are due.","standfirstIds":["m1"],
             "stories":[{"id":"m1","priority":1,"fullText":false}]}
            """, [proofs], extra: owner);

        var failure = await Assert.ThrowsAsync<JobFailedException>(curation.RunAsync);

        Assert.Equal("today_paper_access_changed", failure.ErrorCode);
        Assert.DoesNotContain(retained.Text, Assert.Single(curation.Chat.Sent).Prompt);
        await owner.Received(1).HasAccessAsync(
            Arg.Is<IReadOnlyList<PaperStory>>(stories => stories.Count == 1 && ReferenceEquals(stories[0], retained)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TaskTitlesAndAttributionAreSavedButNeverSentToCopilot()
    {
        var tasks = TaskSnapshot(TaskSourceStatus.Fresh,
            ("Private overdue", new DateDue(new(2026, 12, 20)), false),
            ("Private timed today", new TimedDue(Now), false),
            ("Private date only", new DateDue(new(2026, 12, 21)), false),
            ("Private fourth", new DateDue(new(2026, 12, 21)), false),
            ("Private omitted", new DateDue(new(2026, 12, 21)), false),
            ("Private future date", new DateDue(new(2026, 12, 22)), false),
            ("Private future time", new TimedDue(Now.AddHours(8)), false),
            ("Private completed", new DateDue(new(2026, 12, 20)), true),
            ("Private no date", null, false));
        var unavailable = TaskSnapshot(TaskSourceStatus.Unavailable) with
        {
            Source = tasks.Source with { AccountAlias = "unavailable" },
        };
        await using var services = TaskServices(tasks, unavailable);
        var edition = await ReadAsync(services);
        var owner = Assert.Single(services.GetServices<ITodayPaperContributor>());
        var taskSection = Assert.Single(edition.Sections).Content;
        Assert.Equal(1, taskSection.MoreCount);
        Assert.Equal(PaperSourceState.Failed, Assert.Single(taskSection.Notices).State);
        Assert.Equal(["Private overdue", "Private timed today", "Private date only", "Private fourth"],
            taskSection.Items.Cast<PaperArticle>().Select(article => article.Title));
        Assert.All(taskSection.Items.Cast<PaperArticle>(), article => Assert.Contains("Private account · Private list", article.Text));
        Assert.StartsWith("Overdue", ((PaperArticle)taskSection.Items[0]).Text);
        Assert.StartsWith("Due today", ((PaperArticle)taskSection.Items[1]).Text);

        var baseline = CurationEdition(out var proofs, out _);
        var curation = new CurationHost(baseline with { Sections = [..baseline.Sections, ..edition.Sections] }, """
            {"lead":"m1","layout":"frontPage","standfirst":"Proofs are due.","standfirstIds":["m1"],
             "stories":[{"id":"m1","priority":1,"fullText":false}]}
            """, [proofs], extra: owner);
        var result = await curation.RunAsync();

        var dispatch = Assert.Single(curation.Chat.Sent);
        Assert.DoesNotContain("Private", dispatch.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Private", dispatch.Options.Instructions!, StringComparison.Ordinal);
        var saved = TodayPaperSnapshot.ReadEdition(result.Result)!;
        var savedTasks = Assert.Single(saved.Sections, section => section.Descriptor.Id == owner.Section.Id).Content;
        Assert.Equal(taskSection.Items, savedTasks.Items);
        Assert.Equal(taskSection.Notices, savedTasks.Notices);
        Assert.Equal(1, savedTasks.MoreCount);

        var tasksOnly = new CurationHost(edition, "", [], extra: owner);
        var local = TodayPaperSnapshot.ReadEdition((await tasksOnly.RunAsync()).Result)!;
        Assert.Null(local.Curation);
        Assert.Equal(taskSection.Items, Assert.Single(local.Sections).Content.Items);
        Assert.Empty(tasksOnly.Chat.Sent);

        services.GetRequiredService<IConnectedAccountRevisions>().ReadAsync<ITaskReadFeature>(Arg.Any<ITayOsUser>(), tasks.Source.AccountAlias, default)
            .Returns((Guid?)null);
        var failure = await Assert.ThrowsAsync<JobFailedException>(tasksOnly.RunAsync);
        Assert.Equal("today_paper_access_changed", failure.ErrorCode);
        Assert.Empty(tasksOnly.Chat.Sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PaperDoesNotArchiveNonArchiveableTaskTitlesOrCounts(bool includeRealTasks)
    {
        TaskDue overdue = new DateDue(new(2026, 12, 20));
        var sample = TaskSnapshot("sample-account", TaskSourceStatus.Fresh,
            ("Sample 1", overdue, false),
            ("Sample 2", overdue, false),
            ("Sample 3", overdue, false),
            ("Sample 4", overdue, false),
            ("Sample 5", overdue, false)) with { CanArchive = false };
        var real = TaskSnapshot(TaskSourceStatus.Fresh,
            ("Real task due today", new DateDue(new(2026, 12, 21)), false));
        await using var services = TaskServices(includeRealTasks ? [sample, real] : [sample]);
        var edition = await Source(services).ReadAsync(Pacific, null, default);
        var owner = Assert.Single(services.GetServices<ITodayPaperContributor>());
        var curation = new CurationHost(edition, "", [], extra: owner);

        if (includeRealTasks)
        {
            var saved = TodayPaperSnapshot.ReadEdition((await curation.RunAsync()).Result)!;
            var tasks = Assert.Single(saved.Sections).Content;
            Assert.Equal(0, tasks.MoreCount);
            Assert.Equal("Real task due today", Assert.IsType<PaperArticle>(Assert.Single(tasks.Items)).Title);
        }
        else
        {
            var tasks = Assert.Single(edition.Sections).Content;
            Assert.Equal(0, tasks.MoreCount);
            Assert.Empty(tasks.Items);
            var failure = await Assert.ThrowsAsync<JobFailedException>(curation.RunAsync);
            Assert.Equal("today_paper_empty", failure.ErrorCode);
        }
        Assert.Empty(curation.Chat.Sent);
    }

    [Theory]
    [InlineData(null, PaperSourceState.Disabled)]
    [InlineData(TaskSourceStatus.Unavailable, PaperSourceState.Failed)]
    [InlineData(TaskSourceStatus.Reconnect, PaperSourceState.Failed)]
    [InlineData(TaskSourceStatus.NotRefreshed, PaperSourceState.Failed)]
    [InlineData(TaskSourceStatus.Fresh, null)]
    [InlineData(TaskSourceStatus.Stale, PaperSourceState.Stale)]
    public async Task TaskSectionDistinguishesUnavailableAccessFromASuccessfulEmptySnapshot(
        TaskSourceStatus? status, PaperSourceState? expected)
    {
        await using var services = TaskServices(status is { } value ? [TaskSnapshot(value)] : []);
        var section = Assert.Single((await ReadAsync(services)).Sections).Content;
        Assert.Empty(section.Items);
        if (expected is { } state)
            Assert.Equal(state, Assert.Single(section.Notices).State);
        else
            Assert.Empty(section.Notices);
    }

    [Fact]
    public async Task EmptySavedTasksWarnWhenAnotherAccountLacksTasksAccess()
    {
        var gaps = Substitute.For<IConnectedAccountAccessGaps>();
        gaps.ReadMissingAsync(ConnectedAccountAccess.TasksRead, default)
            .Returns([new("ungranted", "Mail only", ConnectedAccountAccess.TasksRead)]);
        await using var services = TaskServices([TaskSnapshot(TaskSourceStatus.Fresh)], gaps);
        var section = Assert.Single((await ReadAsync(services)).Sections).Content;

        Assert.Empty(section.Items);
        Assert.Equal(PaperSourceState.Missing, Assert.Single(section.Notices).State);
    }

    private static TaskSourceSnapshot TaskSnapshot(TaskSourceStatus status,
        params (string Title, TaskDue? Due, bool Completed)[] items) =>
        TaskSnapshot("test-account", status, items);

    private static TaskSourceSnapshot TaskSnapshot(string accountAlias, TaskSourceStatus status,
        params (string Title, TaskDue? Due, bool Completed)[] items)
    {
        var list = new TaskListKey(accountAlias, "test-list");
        return new(new(Guid.NewGuid(), list.AccountAlias, Guid.NewGuid()), "Private account", false, status,
            status is TaskSourceStatus.Fresh or TaskSourceStatus.Stale ? Now : null,
            [new(new(list, "Private list"), items.Select((item, i) =>
                new TaskItem(new(list, $"{i}"), new(item.Title, "Private notes", item.Due), item.Completed, "v1")).ToArray())]);
    }

    private static ServiceProvider TaskServices(params TaskSourceSnapshot[] sources) => TaskServices(sources, null);

    private static ServiceProvider TaskServices(TaskSourceSnapshot[] sources, IConnectedAccountAccessGaps? gaps)
    {
        var host = Host.CreateApplicationBuilder();
        var snapshots = Substitute.For<ITaskSnapshots>();
        snapshots.ReadAsync(default).Returns(sources);
        var revisions = Substitute.For<IConnectedAccountRevisions>();
        foreach (var source in sources)
            revisions.ReadAsync<ITaskReadFeature>(Arg.Any<ITayOsUser>(), source.Source.AccountAlias, default).Returns(source.Source.Revision);
        var tasks = Substitute.For<IUserTasks>();
        tasks.Snapshots.Returns(snapshots);
        var features = new FeatureCollection();
        features.Set(tasks);
        var user = Substitute.For<ITayOsUser>();
        user.Features.Returns(features);
        host.TayOs.AddTasks();
        host.Services.AddSingleton(user).AddSingleton(revisions);
        if (gaps is not null)
            host.Services.AddSingleton(gaps);
        return BuildSourceServices(host);
    }

    private static readonly DailyWeather Forecast = new("Home", new(2026, 12, 21), 54, 41, 40, true, Now.AddMinutes(-5));

    private static TodayPaperSource Source(IServiceProvider services) =>
        new(services.GetServices<ITodayPaperContributor>(), new TodayPaperFailures(new TransientDatabaseFailureDetector()),
            new FakeTimeProvider(Now), NullLogger<TodayPaperSource>.Instance);

    // The edition is read for the user it's handed, never for one resolved from services.
    private static Task<TodayPaperEdition> ReadAsync(IServiceProvider services) =>
        Source(services).ReadAsync(services.GetService<ITayOsUser>() ?? UserWith(new FeatureCollection()), Pacific, null, default);

    private static ITayOsUser UserWith(IFeatureCollection features)
    {
        var user = Substitute.For<ITayOsUser>();
        user.Features.Returns(features);
        return user;
    }

    /// <summary>Builds the module contributors and puts the registered fakes on the user the edition is read for.</summary>
    private static ServiceProvider BuildSourceServices(HostApplicationBuilder host, IJobStateStore? jobs = null)
    {
        T? Registered<T>() where T : class =>
            host.Services.LastOrDefault(service => service.ServiceType == typeof(T))?.ImplementationInstance as T;

        var user = Registered<ITayOsUser>() ?? UserWith(new FeatureCollection());
        var features = user.Features;
        if (Registered<ISavedTodayInbox>() is { } inbox)
            features.Set(MailFor(inbox));
        if (Registered<ICalendarAgenda>() is { } calendar)
            features.Set(calendar);
        if (Registered<IConnectedAccountAccessGaps>() is { } gaps)
            features.Set(gaps);
        if (Registered<INewsGroupedDigestReader>() is { } digest)
        {
            var news = Substitute.For<IUserNews>();
            news.GroupedDigest.Returns(digest);
            news.Preferences.Returns(Registered<INewsPreferenceSettings>() ?? Substitute.For<INewsPreferenceSettings>());
            features.Set(news);
        }
        features.Set(jobs ?? Substitute.For<IJobStateStore>());
        host.Services.TryAddSingleton(user);
        host.Services.TryAddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        return host.Services.BuildServiceProvider();
    }

    private static IUserMail MailFor(ISavedTodayInbox inbox)
    {
        var mail = Substitute.For<IUserMail>();
        mail.SavedToday.Returns(inbox);
        return mail;
    }

    private static ServiceProvider CandidateServices()
    {
        var host = Host.CreateApplicationBuilder();
        host.Services.AddSingleton(Substitute.For<ICalendarAgenda>()).AddSingleton(Substitute.For<ISavedTodayInbox>())
            .AddSingleton(Substitute.For<INewsGroupedDigestReader>()).AddSingleton(Substitute.For<INewsPreferenceSettings>());
        host.TayOs.AddCalendar().AddMail().AddNews();
        return BuildSourceServices(host);
    }

    private static Dictionary<string, PaperCandidate> Candidates(IServiceProvider services) =>
        TodayPaperCurationJobHandler.Candidates(CurationEdition(out _, out _),
                services.GetServices<ITodayPaperContributor>().ToDictionary(owner => owner.Section.Id, StringComparer.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value.Value, StringComparer.Ordinal);

    private static TodayPaperEdition CurationEdition(out PaperCorrespondence proofs, out PaperCorrespondence invoice)
    {
        proofs = new PaperCorrespondence(new("office", "Office", "proofs", 2, "Sam Rivera", "Review the proofs", Now.AddHours(-3),
            "https://mail.example.com/proofs"), "Confirm the proofs before the print run.");
        invoice = new PaperCorrespondence(new("office", "Office", "invoice", 1, "Billing", "Invoice", Now.AddHours(-4), null), null);
        var appointment = new PaperAppointment(new("office", "work", "Work"), Event("Handoff", Now.AddHours(1)));
        var news = new PaperReport([new("The library will pilot later hours.", ["article"])],
            [new("article", "https://ledger.example.com/library", "Civic Ledger", false)], false);
        return TodayPaperEdition.FromSections(Now, Pacific, null,
            [
                new(new("agenda", "Calendar", 10, PaperSectionPresentation.Schedule, KeepAll: true), new([appointment], [])),
                new(new("mail", "Inbox", 20, PaperSectionPresentation.Correspondence), new([proofs, invoice], [])),
                new(new("news", "News", 30, PaperSectionPresentation.Reports), new([news], [])),
            ], proofs);
    }

    private static CalendarEvent Event(string title, DateTimeOffset start) =>
        new(title, null, title, start, start.AddMinutes(45), null, null, "busy", "accepted", false);

    private static BriefingMessage Briefing(InboxMessageView message, string summary) => new(message.MessageId, message.ContentVersion,
        message.Sender, message.Subject, BriefingSection.NeedsYou, BriefingSection.NeedsYou, summary, "", [], false);

    private sealed class CurationHost
    {
        private readonly TodayPaperCurationJobHandler _handler;
        private readonly ITayOsUser _user;
        private readonly Guid _owner = Guid.NewGuid();

        public CurationHost(TodayPaperEdition edition, string reply, PaperCorrespondence[] current, bool mail = true,
            ITodayPaperContributor? extra = null)
        {
            var source = Substitute.For<ITodayPaperSource>();
            Chat = new RecordingChatClient(reply);
            Inbox.ReadNeedsYouAsync(Arg.Any<CancellationToken>()).Returns(new InboxToday(
                [new("office", "test", "Office", InboxSyncStatus.Succeeded, Now, Now, null)],
                new(InboxGroup.NeedsYou, current.Length, current.Select(story => new InboxMessageView(story.Facts.MailboxAlias,
                    story.Facts.MessageId, story.Facts.Sender, story.Facts.Subject, story.Facts.ReceivedAt, false, null,
                    MailCategory.Reply, null, null) { ContentVersion = story.Facts.ContentVersion }).ToArray())));
            var calendar = Substitute.For<ICalendarAgenda>();
            calendar.ReadAsync(Arg.Any<CancellationToken>()).Returns([new("office", "Office", null, [], Now)]);
            var accountFeatures = new FeatureCollection();
            accountFeatures.Set(Bodies);
            var account = Substitute.For<IConnectedAccount>();
            account.Features.Returns(accountFeatures);
            var userFeatures = new FeatureCollection();
            userFeatures.AddKeyed("office", account);
            userFeatures.Set<IChatClient>(Chat);
            if (mail)
                userFeatures.Set(MailFor(Inbox));
            _user = Substitute.For<ITayOsUser>();
            _user.Id.Returns(_owner);
            _user.Features.Returns(userFeatures);
            var host = Host.CreateApplicationBuilder();
            host.Services.AddSingleton(calendar).AddSingleton(_user)
                .AddSingleton(Substitute.For<INewsGroupedDigestReader>()).AddSingleton(Substitute.For<INewsPreferenceSettings>());
            host.TayOs.AddCalendar().AddNews();
            if (mail)
                host.TayOs.AddMail();
            if (extra is not null)
                host.Services.AddSingleton(extra);
            var contributors = BuildSourceServices(host).GetServices<ITodayPaperContributor>().ToArray();
            // As the real source does, the Mail and Calendar sections are read for the edition's user before curation rechecks them.
            source.ReadAsync(_user, Arg.Any<TimeZoneInfo>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                var readContext = new PaperReadContext(Now, call.Arg<TimeZoneInfo>()) { User = call.Arg<ITayOsUser>() };
                foreach (var contributor in contributors.Where(contributor => contributor.Section.Id is "mail" or "agenda"))
                    await contributor.ReadAsync(readContext, call.Arg<CancellationToken>());
                return edition;
            });
            _handler = new(source, contributors, new FakeTimeProvider(Now));
        }

        public ISavedTodayInbox Inbox { get; } = Substitute.For<ISavedTodayInbox>();
        public IMessageBodyFeature Bodies { get; } = Substitute.For<IMessageBodyFeature>();
        public RecordingChatClient Chat { get; }

        public Task<JobOutcome> RunAsync() => _handler.RunAsync(new(Pacific.Id),
            TestUsers.Execution(new JobSnapshot { Id = Guid.NewGuid(), OwnerId = _owner, Kind = TodayPaperJobKinds.CurateTodayPaper },
                leases: null!, user: _user, connection: JobConnection.None), default);
    }

    /// <summary>Runs the dispatch check as the Copilot client does, then records what would leave Taylor OS.</summary>
    private sealed class RecordingChatClient(string reply) : IChatClient
    {
        public List<(string Prompt, ChatOptions Options)> Sent { get; } = [];

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (options?.AdditionalProperties?.TryGetValue(AiChatOptions.BeforeDispatch, out var check) == true)
                await ((Func<CancellationToken, Task>)check!)(cancellationToken);
            Sent.Add((string.Join("\n", messages.Select(message => message.Text)), options!));
            return new(new ChatMessage(ChatRole.Assistant, reply));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
