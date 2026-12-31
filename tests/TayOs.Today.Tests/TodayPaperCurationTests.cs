using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.News;
using TayOs.Accounts;
using TayOs.Papers;
using TayOs.Calendar;
using TayOs.Mail;
using TayOs.Services.News;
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
        // Arrange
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
        await using var services = BuildSourceServices(host, out var user, jobs: jobs);

        // Act
        var edition = await ReadAsync(services, user);

        // Assert
        Assert.Equal(["agenda", "mail", "news"], edition.Sections.Select(section => section.Descriptor.Id));
        var agenda = edition.Sections[0].Content;
        var inboxSection = edition.Sections[1].Content;
        Assert.Equal("Today in Pacific", Assert.IsType<PaperAppointment>(Assert.Single(agenda.Items)).Event.Title);
        Assert.Contains(agenda.Notices, notice => notice.State == PaperSourceState.Stale);
        Assert.Contains(agenda.Notices, notice => notice.State == PaperSourceState.Failed);
        Assert.Equal(["Current summary", null, null], inboxSection.Items.Cast<PaperCorrespondence>().Select(story => story.SavedSummary));
        Assert.Same(inboxSection.Items[0], edition.Lead);
        Assert.Contains(inboxSection.Notices, notice => notice.State == PaperSourceState.Stale);
        Assert.Equal(PaperSourceState.Failed, Assert.Single(edition.Sections[2].Content.Notices).State);
    }

    [Fact]
    public async Task AnEditionWithNoContributorsIsEmpty()
    {
        // Arrange
        await using var none = new ServiceCollection().BuildServiceProvider();

        // Act
        var empty = await ReadAsync(none);

        // Assert
        Assert.Empty(empty.Sections);
        Assert.Empty(empty.Masthead);
        Assert.Null(empty.Lead);
    }

    [Fact]
    public async Task OnlyRegisteredSectionsAreIncludedAndCalendarAccessGapsComeFromTheHost()
    {
        // Arrange
        var calendar = Substitute.For<ICalendarAgenda>();
        calendar.ReadAsync(default).Returns([]);
        var gaps = Substitute.For<IConnectedAccountAccessGaps>();
        gaps.ReadMissingAsync(CalendarAccountAccess.Read, default)
            .Returns([new ConnectedAccountAccessGap("mail-only", "Mail only", CalendarAccountAccess.Read)]);
        var host = Host.CreateApplicationBuilder();
        host.Services.AddSingleton(calendar).AddSingleton(gaps);
        host.TayOs.AddCalendar();
        await using var calendarOnly = BuildSourceServices(host, out var user);

        // Act
        var agenda = await ReadAsync(calendarOnly, user);

        // Assert
        var section = Assert.Single(agenda.Sections);
        Assert.Equal("agenda", section.Descriptor.Id);
        Assert.Equal(new PaperSourceNotice(PaperSourceState.Missing, "Calendar access is missing for Mail only."),
            Assert.Single(section.Content.Notices));
    }

    [Fact]
    public async Task RegisteredMastheadContributionsUseTheOwnerAndDeviceDayWithoutBecomingStories()
    {
        // Arrange
        var user = UserWith(new FeatureCollection());
        var contributor = Substitute.For<ITodayPaperMastheadContributor>();
        contributor.ReadAsync(Arg.Is<PaperReadContext>(context => context.User == user && context.Date == new DateOnly(2026, 12, 21)), default)
            .Returns(Masthead);
        var quiet = Substitute.For<ITodayPaperMastheadContributor>();
        await using var services = new ServiceCollection().AddSingleton(quiet).AddSingleton(contributor).BuildServiceProvider();

        // Act
        var edition = await ReadAsync(services, user);

        // Assert
        Assert.Equal(Masthead, Assert.Single(edition.Masthead));
        Assert.Empty(edition.Sections);
        Assert.Null(edition.Lead);
    }

    [Fact]
    public void CurationOrdersPicksByPriorityAndKeepsOnlyKnownReferences()
    {
        // Arrange
        using var services = CandidateServices();
        var candidates = Candidates(services);

        var reply = """
            {"lead":"m1","layout":"deskEdition","standfirst":"Proofs are due before the 9 AM handoff.",
             "standfirstIds":["m1","e1"],
             "stories":[{"id":"n1","priority":3,"fullText":false},{"id":"m1","priority":1,"fullText":true},
                        {"id":"e1","priority":2,"fullText":false}]}
            """;

        // Act
        var selection = TodayPaperCurationJobHandler.Validate(reply, candidates);

        // Assert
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
        // Arrange
        using var services = CandidateServices();
        var candidates = Candidates(services);

        // Act
        var failure = Assert.Throws<JobFailedException>(() => TodayPaperCurationJobHandler.Validate(reply, candidates));

        // Assert
        Assert.Equal("invalid_ai_output", failure.ErrorCode);
    }

    [Fact]
    public async Task CurationLoadsOnlyCurrentNominatedMessagesAndSavesARebuildableSnapshot()
    {
        // Arrange
        var edition = CurationEdition(out var proofs, out var invoice) with { Masthead = [Masthead] };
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

        // Act
        var outcome = await curation.RunAsync();

        // Assert
        var json = System.Text.Json.JsonSerializer.Serialize(outcome.Result);
        var curated = TodayPaperSnapshot.ReadEdition(JsonSerializer.Deserialize<JobResult>(json))!;
        Assert.Equal(Pacific.Id, curated.Zone.Id);
        Assert.Equal(PaperLayout.FrontPage, curated.Curation!.Layout);
        Assert.Equal(edition.Sections.Select(section => section.Descriptor), curated.Sections.Select(section => section.Descriptor));
        var correspondence = curated.Sections.Single(section => section.Descriptor.Id == "mail").Content.Items.Cast<PaperCorrespondence>().ToArray();
        Assert.Equal(["Review the proofs", "Invoice"], correspondence.Select(story => story.Facts.Subject));
        Assert.Same(correspondence[0], curated.Lead);
        Assert.Equal(new PaperFullText(PaperFullTextState.Loaded, "Line one\n<b>Line two</b>"), correspondence[0].FullText);
        Assert.Equal(PaperFullTextState.Unavailable, correspondence[1].FullText!.State);
        Assert.Empty(curated.Sections.Single(section => section.Descriptor.Id == "news").Content.Items);
        var appointment = Assert.IsType<PaperAppointment>(Assert.Single(curated.Sections.Single(section => section.Descriptor.Id == "agenda").Content.Items));
        Assert.Equal(Assert.IsType<PaperAppointment>(edition.Sections.Single(section => section.Descriptor.Id == "agenda").Content.Items[0]).Event.Start, appointment.Event.Start);
        Assert.Equal(Masthead, Assert.Single(curated.Masthead));
        await curation.Bodies.DidNotReceive().ReadBodyAsync(invoice.Facts.MessageId, Arg.Any<ProviderRequestCheck>(), Arg.Any<CancellationToken>());
        var (prompt, options) = Assert.Single(curation.Chat.Sent);
        Assert.Equal(true, options.AdditionalProperties![AiChatOptions.DiscardSessionFiles]);
        Assert.DoesNotContain("Line one", prompt);
        Assert.DoesNotContain(Masthead.Text!, prompt);
        Assert.Contains("Confirm the proofs", prompt);
    }

    [Fact]
    public void ACurrentSnapshotRequiresMastheadContentEvenWhenEmpty()
    {
        // Arrange
        using var snapshot = System.Text.Json.JsonDocument.Parse("""
            {
              "PreparedAt": "2026-12-21T16:00:00Z", "ZoneId": "America/Los_Angeles", "Sections": []
            }
            """);
        var result = new JobResult([], [], 1, 0)
        {
            Sections = new() { [TodayPaperSnapshot.SectionName] = snapshot.RootElement },
        };

        // Act & Assert
        Assert.Throws<JsonException>(() => TodayPaperSnapshot.ReadEdition(result));
    }

    [Fact]
    public async Task CurationLabelsProviderFailures()
    {
        // Arrange
        var edition = CurationEdition(out var proofs, out _);
        var curation = new CurationHost(edition, """
            {"lead":"m1","layout":"frontPage","standfirst":"Proofs are due.","standfirstIds":["m1"],
             "stories":[{"id":"m1","priority":1,"fullText":true}]}
            """, current: [proofs]);
        curation.Bodies.ReadBodyAsync(default!, default!, default).ReturnsForAnyArgs<ConversationMessage>(
            _ => throw new AccountProviderException(AccountProviderFailure.Incomplete));

        // Act
        var outcome = await curation.RunAsync();

        // Assert
        var story = Assert.IsType<PaperCorrespondence>(Assert.Single(
            TodayPaperSnapshot.ReadEdition(outcome.Result)!.Sections.Single(section => section.Descriptor.Id == "mail").Content.Items));
        Assert.Equal(new PaperFullText(PaperFullTextState.Unavailable, "The mail provider couldn't return the full message."), story.FullText);
    }

    [Fact]
    public async Task CurationFailsVisiblyOnInvalidModelOutput()
    {
        // Arrange
        var edition = CurationEdition(out var proofs, out _);
        var invalid = new CurationHost(edition, """{"lead":"x","layout":"frontPage","standfirst":"","standfirstIds":[],"stories":[]}""", [proofs]);

        // Act
        var failure = await Assert.ThrowsAsync<JobFailedException>(invalid.RunAsync);

        // Assert
        Assert.Equal("invalid_ai_output", failure.ErrorCode);
    }

    [Fact]
    public async Task CurationSendsNothingWhenMailboxAccessIsRevokedBeforeDispatch()
    {
        // Arrange
        var edition = CurationEdition(out var proofs, out _);
        var curation = new CurationHost(edition, "{}", current: [proofs]);
        var readable = await curation.Inbox.ReadNeedsYouAsync(default);
        curation.Inbox.ReadNeedsYouAsync(Arg.Any<CancellationToken>()).Returns(readable,
            readable with { Mailboxes = [readable.Mailboxes[0] with { CanReadMail = false }] });

        // Act
        var failure = await Assert.ThrowsAsync<JobFailedException>(curation.RunAsync);

        // Assert
        Assert.Equal("today_paper_access_changed", failure.ErrorCode);
        Assert.Empty(curation.Chat.Sent);
    }

    [Fact]
    public async Task CurationFailsWhenTheMailModuleIsntInstalledForMailCandidates()
    {
        // Arrange
        var edition = CurationEdition(out _, out _);
        var curation = new CurationHost(edition, "{}", current: [], mail: false);

        // Act
        var failure = await Assert.ThrowsAsync<JobFailedException>(curation.RunAsync);

        // Assert
        Assert.Equal("today_paper_access_changed", failure.ErrorCode);
        Assert.Empty(curation.Chat.Sent);
    }

    [Fact]
    public async Task CurationRechecksRetainedStoriesEvenWhenTheirSectionSentNoCandidates()
    {
        // Arrange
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

        // Act
        var failure = await Assert.ThrowsAsync<JobFailedException>(curation.RunAsync);

        // Assert
        Assert.Equal("today_paper_access_changed", failure.ErrorCode);
        Assert.DoesNotContain(retained.Text, Assert.Single(curation.Chat.Sent).Prompt);
        await owner.Received(1).HasAccessAsync(
            Arg.Is<IReadOnlyList<PaperStory>>(stories => stories.Count == 1 && ReferenceEquals(stories[0], retained)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CurationSendsAndSavesOnlyWhatEachStorysSourceAccountAllows()
    {
        // Arrange
        var edition = SourcesEdition(out var owner);
        var curation = new CurationHost(edition, """
            {"lead":"s0","layout":"frontPage","standfirst":"The open story leads.","standfirstIds":["s0"],
             "stories":[{"id":"s0","priority":1,"fullText":false}]}
            """, [], mail: false, extra: owner, accounts: SourceAccounts);

        // Act
        var outcome = await curation.RunAsync();

        // Assert
        var prompt = Assert.Single(curation.Chat.Sent).Prompt;
        Assert.Contains("Open story", prompt, StringComparison.Ordinal);
        Assert.All(["Selected story", "Never story", "Gone story", "Sensitive story"],
            title => Assert.DoesNotContain(title, prompt, StringComparison.Ordinal));
        var saved = TodayPaperSnapshot.ReadEdition(outcome.Result)!;
        var kept = Assert.Single(saved.Sections).Content.Items.Cast<PaperArticle>().ToArray();
        Assert.Equal(["Open story", "Selected story"], kept.Select(story => story.Title));
        Assert.Equal([Now.AddHours(2), null], kept.Select(story => story.ExpiresAt));
        Assert.Same(kept[0], saved.Lead);
        Assert.Equal(Now.AddHours(2), saved.Curation!.ExpiresAt);
    }

    [Fact]
    public async Task AStoryItsContributorMarksSensitiveWhenEnrichingIsNotSaved()
    {
        // Arrange
        var edition = SourcesEdition(out var owner);
        owner.EnrichAsync(Arg.Any<ITayOsUser>(), Arg.Any<PaperStory>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<PaperStory>() with { Sensitive = true, SourceAccount = null });
        var curation = new CurationHost(edition, """
            {"lead":"s0","layout":"frontPage","standfirst":"The open story leads.","standfirstIds":["s0"],
             "stories":[{"id":"s0","priority":1,"fullText":true}]}
            """, [], mail: false, extra: owner, accounts: SourceAccounts);

        // Act
        var outcome = await curation.RunAsync();

        // Assert
        var saved = TodayPaperSnapshot.ReadEdition(outcome.Result)!;
        Assert.Equal(["Selected story"],
            Assert.Single(saved.Sections).Content.Items.Cast<PaperArticle>().Select(story => story.Title));
        Assert.Null(saved.Lead);
    }

    [Fact]
    public async Task TasksFromADisplayOnlyAccountAreNotSaved()
    {
        // Arrange
        var hidden = TaskSnapshot("never", TaskSourceStatus.Fresh, ("Hidden task", new DateDue(new(2026, 12, 21)), false));
        var shown = TaskSnapshot(TaskSourceStatus.Fresh, ("Shown task", new DateDue(new(2026, 12, 21)), false));
        await using var services = TaskServices([hidden, shown], out var user);
        var edition = await ReadAsync(services, user);
        var owner = services.GetServices<ITodayPaperContributor>().Single();
        var curation = new CurationHost(edition, "", [], extra: owner,
            grants: user.Features.GetRequiredFeature<IUserAccountGrants>(), accounts: SourceAccounts);

        // Act
        var outcome = await curation.RunAsync();

        // Assert
        var saved = TodayPaperSnapshot.ReadEdition(outcome.Result)!;
        Assert.Equal(["Shown task"], Assert.Single(saved.Sections).Content.Items.Cast<PaperArticle>().Select(story => story.Title));
    }

    [Fact]
    public async Task AnEditionSavedWithoutCopilotKeepsNoDisplayOnlyOrSensitiveStory()
    {
        // Arrange
        var edition = SourcesEdition(out var owner);
        var accounts = SourceAccounts.ToDictionary();
        accounts["open"] = new(ModelUse.OnlyWhenSelected, TimeSpan.FromHours(2));
        var curation = new CurationHost(edition, "", [], mail: false, extra: owner, accounts: accounts);

        // Act
        var outcome = await curation.RunAsync();

        // Assert
        Assert.Empty(curation.Chat.Sent);
        var saved = TodayPaperSnapshot.ReadEdition(outcome.Result)!;
        Assert.Null(saved.Curation);
        Assert.Equal(["Open story", "Selected story"],
            Assert.Single(saved.Sections).Content.Items.Cast<PaperArticle>().Select(story => story.Title));
    }

    [Fact]
    public async Task ASavedEditionHidesStoriesPastTheirSourcesMaximumCacheAge()
    {
        // Arrange
        var expired = new PaperArticle("Expired story", "Kept too long.") { ExpiresAt = Now.AddMinutes(-1) };
        var current = new PaperArticle("Current story", "Still fresh.") { ExpiresAt = Now.AddMinutes(1) };
        var lasting = new PaperArticle("Lasting story", "No limit.");
        var descriptor = new PaperSectionDescriptor("sources-test", "Sources", 40);
        var snapshot = new TodayPaperSnapshot(Now.AddHours(-2), Pacific.Id, null,
            [new(descriptor, new([expired, current, lasting], []))], new(descriptor.Id, 0),
            new(Now.AddHours(-2), "The expired story leads.", PaperLayout.FrontPage) { ExpiresAt = Now.AddMinutes(-1) }, []);
        var job = new JobState { Status = WorkItemStatus.Completed, Kind = TodayPaperJobKinds.CurateTodayPaper };
        var jobs = Substitute.For<IJobStateStore>();
        jobs.ReadLatestAsync(TodayPaperJobKinds.CurateTodayPaper, null, Arg.Any<CancellationToken>()).Returns(job);
        jobs.TryReadResult(job, out Arg.Any<JobResult?>()).Returns(call =>
        {
            call[1] = new JobResult([], [], 1, 0).WithSection(TodayPaperSnapshot.SectionName, snapshot);
            return true;
        });
        var features = new FeatureCollection();
        features.Set(jobs);
        var curations = new TodayPaperCurations(NullLogger<TodayPaperCurations>.Instance, new FakeTimeProvider(Now));

        // Act
        var state = await curations.ReadAsync(UserWith(features), default);

        // Assert
        var edition = state.Completed!;
        Assert.Equal(["Current story", "Lasting story"],
            Assert.Single(edition.Sections).Content.Items.Cast<PaperArticle>().Select(story => story.Title));
        Assert.Null(edition.Lead);
        Assert.Null(edition.Curation);
    }

    [Fact]
    public async Task TheTaskSectionShowsAtMostFourDueItemsWithAttribution()
    {
        // Arrange
        await using var services = TaskServices(DueTaskSnapshots(), out var user);

        // Act
        var edition = await ReadAsync(services, user);

        // Assert
        var taskSection = Assert.Single(edition.Sections).Content;
        Assert.Equal(1, taskSection.MoreCount);
        Assert.Equal(PaperSourceState.Failed, Assert.Single(taskSection.Notices).State);
        Assert.Equal(["Private overdue", "Private timed today", "Private date only", "Private fourth"],
            taskSection.Items.Cast<PaperArticle>().Select(article => article.Title));
        Assert.All(taskSection.Items.Cast<PaperArticle>(), article => Assert.Contains("Private account · Private list", article.Text));
        Assert.StartsWith("Overdue", ((PaperArticle)taskSection.Items[0]).Text);
        Assert.StartsWith("Due today", ((PaperArticle)taskSection.Items[1]).Text);
    }

    [Fact]
    public async Task TaskTitlesAndAttributionAreSavedButNeverSentToCopilot()
    {
        // Arrange
        await using var services = TaskServices(DueTaskSnapshots(), out var user);
        var edition = await ReadAsync(services, user);
        var owner = services.GetServices<ITodayPaperContributor>().Single();
        var taskSection = edition.Sections.Single().Content;
        var baseline = CurationEdition(out var proofs, out _);
        var grants = user.Features.GetRequiredFeature<IUserAccountGrants>();
        var curation = new CurationHost(baseline with { Sections = [..baseline.Sections, ..edition.Sections] }, """
            {"lead":"m1","layout":"frontPage","standfirst":"Proofs are due.","standfirstIds":["m1"],
             "stories":[{"id":"m1","priority":1,"fullText":false}]}
            """, [proofs], extra: owner, grants: grants);

        // Act
        var result = await curation.RunAsync();

        // Assert
        var dispatch = Assert.Single(curation.Chat.Sent);
        Assert.DoesNotContain("Private", dispatch.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Private", dispatch.Options.Instructions!, StringComparison.Ordinal);
        var saved = TodayPaperSnapshot.ReadEdition(result.Result)!;
        var savedTasks = Assert.Single(saved.Sections, section => section.Descriptor.Id == owner.Section.Id).Content;
        Assert.Equal(taskSection.Items, savedTasks.Items);
        Assert.Equal(taskSection.Notices, savedTasks.Notices);
        Assert.Equal(1, savedTasks.MoreCount);
    }

    [Fact]
    public async Task ATasksOnlyEditionIsSavedWithoutDispatchingToCopilot()
    {
        // Arrange
        await using var services = TaskServices(DueTaskSnapshots(), out var user);
        var edition = await ReadAsync(services, user);
        var owner = services.GetServices<ITodayPaperContributor>().Single();
        var grants = user.Features.GetRequiredFeature<IUserAccountGrants>();
        var tasksOnly = new CurationHost(edition, "", [], extra: owner, grants: grants);

        // Act
        var outcome = await tasksOnly.RunAsync();

        // Assert
        var local = TodayPaperSnapshot.ReadEdition(outcome.Result)!;
        Assert.Null(local.Curation);
        Assert.Equal(edition.Sections.Single().Content.Items, Assert.Single(local.Sections).Content.Items);
        Assert.Empty(tasksOnly.Chat.Sent);
    }

    [Fact]
    public async Task CurationFailsWhenTaskAccessIsRevokedAfterReadingTheEdition()
    {
        // Arrange
        var sources = DueTaskSnapshots();
        await using var services = TaskServices(sources, out var user);
        var edition = await ReadAsync(services, user);
        var owner = services.GetServices<ITodayPaperContributor>().Single();
        var grants = user.Features.GetRequiredFeature<IUserAccountGrants>();
        var tasksOnly = new CurationHost(edition, "", [], extra: owner, grants: grants);
        grants.ReadRevisionAsync<ITaskReadFeature>(sources[0].Source.AccountAlias, default).Returns((Guid?)null);

        // Act
        var failure = await Assert.ThrowsAsync<JobFailedException>(tasksOnly.RunAsync);

        // Assert
        Assert.Equal("today_paper_access_changed", failure.ErrorCode);
        Assert.Empty(tasksOnly.Chat.Sent);
    }

    [Fact]
    public async Task PaperDoesNotArchiveNonArchiveableTaskTitlesOrCounts()
    {
        // Arrange
        var real = TaskSnapshot(TaskSourceStatus.Fresh,
            ("Real task due today", new DateDue(new(2026, 12, 21)), false));
        await using var services = TaskServices([NonArchiveableTasks(), real], out var user);
        var edition = await ReadAsync(services, user);
        var owner = services.GetServices<ITodayPaperContributor>().Single();
        var curation = new CurationHost(edition, "", [], extra: owner);

        // Act
        var outcome = await curation.RunAsync();

        // Assert
        var saved = TodayPaperSnapshot.ReadEdition(outcome.Result)!;
        var tasks = Assert.Single(saved.Sections).Content;
        Assert.Equal(0, tasks.MoreCount);
        Assert.Equal("Real task due today", Assert.IsType<PaperArticle>(Assert.Single(tasks.Items)).Title);
        Assert.Empty(curation.Chat.Sent);
    }

    [Fact]
    public async Task NonArchiveableTasksLeaveTheTaskSectionEmpty()
    {
        // Arrange
        await using var services = TaskServices([NonArchiveableTasks()], out var user);

        // Act
        var edition = await ReadAsync(services, user);

        // Assert
        var tasks = Assert.Single(edition.Sections).Content;
        Assert.Equal(0, tasks.MoreCount);
        Assert.Empty(tasks.Items);
    }

    [Fact]
    public async Task AnEditionWithOnlyNonArchiveableTasksCannotBeCurated()
    {
        // Arrange
        await using var services = TaskServices([NonArchiveableTasks()], out var user);
        var edition = await ReadAsync(services, user);
        var owner = services.GetServices<ITodayPaperContributor>().Single();
        var curation = new CurationHost(edition, "", [], extra: owner);

        // Act
        var failure = await Assert.ThrowsAsync<JobFailedException>(curation.RunAsync);

        // Assert
        Assert.Equal("today_paper_empty", failure.ErrorCode);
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
        // Arrange
        await using var services = TaskServices(status is { } value ? [TaskSnapshot(value)] : [], out var user);

        // Act
        var edition = await ReadAsync(services, user);

        // Assert
        var section = Assert.Single(edition.Sections).Content;
        Assert.Empty(section.Items);
        if (expected is { } state)
            Assert.Equal(state, Assert.Single(section.Notices).State);
        else
            Assert.Empty(section.Notices);
    }

    [Fact]
    public async Task EmptySavedTasksWarnWhenAnotherAccountLacksTasksAccess()
    {
        // Arrange
        var gaps = Substitute.For<IConnectedAccountAccessGaps>();
        gaps.ReadMissingAsync(TasksAccountAccess.Read, default)
            .Returns([new("ungranted", "Mail only", TasksAccountAccess.Read)]);
        await using var services = TaskServices([TaskSnapshot(TaskSourceStatus.Fresh)], out var user, gaps);

        // Act
        var edition = await ReadAsync(services, user);

        // Assert
        var section = Assert.Single(edition.Sections).Content;
        Assert.Empty(section.Items);
        Assert.Equal(PaperSourceState.Missing, Assert.Single(section.Notices).State);
    }

    private static TaskSourceSnapshot[] DueTaskSnapshots()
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
        var unavailable = TaskSnapshot("unavailable", TaskSourceStatus.Unavailable);
        return [tasks, unavailable];
    }

    private static TaskSourceSnapshot NonArchiveableTasks() =>
        TaskSnapshot("sample-account", TaskSourceStatus.Fresh, Enumerable.Range(1, 5)
            .Select(index => (Title: $"Sample {index}", Due: (TaskDue?)new DateDue(new(2026, 12, 20)), Completed: false))
            .ToArray()) with { CanArchive = false };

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

    private static ServiceProvider TaskServices(TaskSourceSnapshot[] sources, out ITayOsUser user, IConnectedAccountAccessGaps? gaps = null)
    {
        var host = Host.CreateApplicationBuilder();
        var snapshots = Substitute.For<ITaskSnapshots>();
        snapshots.ReadAsync(default).Returns(sources);
        var grants = Substitute.For<IUserAccountGrants>();
        foreach (var source in sources)
            grants.ReadRevisionAsync<ITaskReadFeature>(source.Source.AccountAlias, default).Returns(source.Source.Revision);
        var tasks = Substitute.For<IUserTasks>();
        tasks.Snapshots.Returns(snapshots);
        var features = new FeatureCollection();
        features.Set(tasks);
        host.TayOs.AddTasks();
        features.Set(grants);
        if (gaps is not null)
            host.Services.AddSingleton(gaps);
        return BuildSourceServices(host, out user, UserWith(features));
    }

    private static readonly PaperMastheadContent Masthead = new("Display-only edition information");

    private static TodayPaperSource Source(IServiceProvider services) =>
        new(services.GetServices<ITodayPaperContributor>(), services.GetServices<ITodayPaperMastheadContributor>(),
            new TodayPaperFailures(new TransientDatabaseFailureDetector()),
            new FakeTimeProvider(Now), NullLogger<TodayPaperSource>.Instance);

    private static Task<TodayPaperEdition> ReadAsync(IServiceProvider services, ITayOsUser? user = null) =>
        Source(services).ReadAsync(user ?? UserWith(new FeatureCollection()), Pacific, null, default);

    private static ITayOsUser UserWith(IFeatureCollection features)
    {
        var user = Substitute.For<ITayOsUser>();
        user.Features.Returns(features);
        return user;
    }

    /// <summary>Builds the module contributors and puts the registered fakes on the user the edition is read for.</summary>
    private static ServiceProvider BuildSourceServices(HostApplicationBuilder host, out ITayOsUser user,
        ITayOsUser? existing = null, IJobStateStore? jobs = null)
    {
        T? Registered<T>() where T : class =>
            host.Services.LastOrDefault(service => service.ServiceType == typeof(T))?.ImplementationInstance as T;

        user = existing ?? UserWith(new FeatureCollection());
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
        return BuildSourceServices(host, out _);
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

    private static readonly IReadOnlyDictionary<string, AccountDataUse> SourceAccounts = new Dictionary<string, AccountDataUse>
    {
        ["open"] = new(ModelUse.Allowed, TimeSpan.FromHours(2)),
        ["selected"] = new(ModelUse.OnlyWhenSelected),
        ["never"] = new(ModelUse.Never)
    };

    /// <summary>A kept section with one story per data-use case; "gone" names an account the user no longer has.</summary>
    private static TodayPaperEdition SourcesEdition(out ITodayPaperContributor owner)
    {
        PaperStory[] stories =
        [
            new PaperArticle("Open story", "Shared.") { SourceAccount = "open" },
            new PaperArticle("Selected story", "Selected only.") { SourceAccount = "selected" },
            new PaperArticle("Never story", "Display only.") { SourceAccount = "never" },
            new PaperArticle("Gone story", "Account removed.") { SourceAccount = "gone" },
            new PaperArticle("Sensitive story", "Presence detail.") { Sensitive = true }
        ];
        var descriptor = new PaperSectionDescriptor("sources-test", "Sources", 40, KeepAll: true);
        owner = Substitute.For<ITodayPaperContributor>();
        owner.Section.Returns(descriptor);
        owner.Candidates(Arg.Any<PaperSection<PaperStory>>(), Arg.Any<PaperReadContext>()).Returns(call =>
            call.Arg<PaperSection<PaperStory>>().Items.Select((story, index) =>
                new PaperCandidate($"s{index}", story, JsonSerializer.SerializeToElement(((PaperArticle)story).Title), CanEnrich: true)));
        owner.HasAccessAsync(Arg.Any<IReadOnlyList<PaperStory>>(), Arg.Any<CancellationToken>()).Returns(true);
        return TodayPaperEdition.FromSections(Now, Pacific, null, [new(descriptor, new(stories, []))], null);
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
            ITodayPaperContributor? extra = null, IUserAccountGrants? grants = null,
            IReadOnlyDictionary<string, AccountDataUse>? accounts = null)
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
            if (grants is not null)
                userFeatures.Set(grants);
            userFeatures.AddKeyed("office", account);
            // The Tasks fixtures' account is bound unrestricted unless a test sets its policy.
            var policies = new Dictionary<string, AccountDataUse>(accounts ?? new Dictionary<string, AccountDataUse>());
            policies.TryAdd("test-account", AccountDataUse.Unrestricted);
            foreach (var (alias, policy) in policies)
            {
                var restricted = Substitute.For<IConnectedAccount>();
                restricted.Features.Returns(new FeatureCollection { [typeof(AccountDataUse)] = policy });
                userFeatures.AddKeyed(alias, restricted);
            }
            userFeatures.Set<IChatClient>(Chat);
            if (mail)
                userFeatures.Set(MailFor(Inbox));
            _user = Substitute.For<ITayOsUser>();
            _user.Id.Returns(_owner);
            _user.Features.Returns(userFeatures);
            var host = Host.CreateApplicationBuilder();
            host.Services.AddSingleton(calendar)
                .AddSingleton(Substitute.For<INewsGroupedDigestReader>()).AddSingleton(Substitute.For<INewsPreferenceSettings>());
            host.TayOs.AddCalendar().AddNews();
            if (mail)
                host.TayOs.AddMail();
            if (extra is not null)
                host.Services.AddSingleton(extra);
            var contributors = BuildSourceServices(host, out _, _user).GetServices<ITodayPaperContributor>().ToArray();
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
