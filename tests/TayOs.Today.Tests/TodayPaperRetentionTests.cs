using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Papers;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TodayPaperRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);
    private static readonly PaperSectionDescriptor Descriptor = new("sources-test", "Sources", 40);

    [Fact]
    public async Task A_story_from_a_removed_account_is_scrubbed_with_the_curation_and_the_lead_follows_its_story()
    {
        // Arrange
        var snapshot = Snapshot(Now.AddMinutes(-10),
            [Story("Gone story", "gone"), Story("Kept story", "kept")], lead: 1,
            new(Now.AddMinutes(-10), "Summarizes the gone story.", PaperLayout.FrontPage));
        var user = UserWith(("kept", AccountDataUse.Unrestricted));

        // Act
        var scrubbed = await TodayPaperRetention.ScrubAsync(user, snapshot, Now, [], default);

        // Assert
        var edition = scrubbed.ToEdition();
        Assert.Equal(["Kept story"], Titles(scrubbed));
        Assert.Equal("Kept story", Assert.IsType<PaperArticle>(edition.Lead).Title);
        Assert.Null(scrubbed.Curation);
    }

    [Fact]
    public async Task A_story_older_than_its_accounts_maximum_cache_age_is_scrubbed()
    {
        // Arrange
        var snapshot = Snapshot(Now.AddHours(-3), [Story("Old story", "short"), Story("Lasting story", "open")], lead: null,
            curation: null);
        var user = UserWith(("short", new(ModelUse.Allowed, TimeSpan.FromHours(2))), ("open", AccountDataUse.Unrestricted));

        // Act
        var scrubbed = await TodayPaperRetention.ScrubAsync(user, snapshot, Now, [], default);

        // Assert
        Assert.Equal(["Lasting story"], Titles(scrubbed));
    }

    [Fact]
    public async Task An_expired_story_is_scrubbed_but_a_current_curation_is_kept()
    {
        // Arrange
        var curation = new PaperCuration(Now.AddHours(-1), "Still current.", PaperLayout.FrontPage) { ExpiresAt = Now.AddHours(1) };
        var snapshot = Snapshot(Now.AddHours(-1),
            [new PaperArticle("Expired story", "Gone.") { ExpiresAt = Now.AddMinutes(-1) }, Story("Kept story", "open")],
            lead: null, curation);
        var user = UserWith(("open", AccountDataUse.Unrestricted));

        // Act
        var scrubbed = await TodayPaperRetention.ScrubAsync(user, snapshot, Now, [], default);

        // Assert
        Assert.Equal(["Kept story"], Titles(scrubbed));
        Assert.Equal(curation, scrubbed.Curation);
    }

    [Fact]
    public async Task A_snapshot_with_nothing_to_scrub_is_returned_unchanged()
    {
        // Arrange
        var snapshot = Snapshot(Now.AddHours(-1), [Story("Kept story", "open"), new PaperArticle("Local story", "No account.")],
            lead: 0, new(Now.AddHours(-1), "Current.", PaperLayout.FrontPage));
        var user = UserWith(("open", new(ModelUse.Allowed, TimeSpan.FromHours(2))));

        // Act
        var scrubbed = await TodayPaperRetention.ScrubAsync(user, snapshot, Now, [], default);

        // Assert
        Assert.Same(snapshot, scrubbed);
    }

    [Fact]
    public async Task Unreadable_and_incomplete_editions_are_cleared_and_readers_are_told_once()
    {
        // Arrange
        var unreadable = Edition();
        var incomplete = Edition();
        var jobs = Substitute.For<IJobStateStore>();
        jobs.TryReadResult(unreadable, out Arg.Any<JobResult?>()).Returns(false);
        jobs.TryReadResult(incomplete, out Arg.Any<JobResult?>()).Returns(call =>
        {
            call[1] = new JobResult([], [], 1, 0) { Sections = new(StringComparer.Ordinal)
            {
                [TodayPaperSnapshot.SectionName] = JsonSerializer.SerializeToElement(new { PreparedAt = Now, ZoneId = "UTC", Masthead = Array.Empty<object>() }),
                ["other"] = JsonSerializer.SerializeToElement(1)
            } };
            return true;
        });
        var user = UserWith(jobs);
        var changes = Substitute.For<IOwnerChangePublisher>();
        var saves = new Dictionary<Guid, JobResult>();
        var commits = 0;

        // Act
        await Retention(changes).ScrubEditionsAsync(user, [unreadable, incomplete], Now,
            (id, result) => { saves[id] = result; return Task.FromResult(true); }, () => { commits++; return Task.CompletedTask; }, default);

        // Assert
        Assert.Null(saves[unreadable.Id].Sections);
        Assert.Equal(["other"], saves[incomplete.Id].Sections!.Keys);
        Assert.Equal(1, commits);
        changes.Received(1).Publish(user.Id, ChangeTopic.Jobs);
    }

    [Fact]
    public async Task An_edition_with_nothing_to_scrub_is_not_saved_and_readers_are_not_told()
    {
        // Arrange
        var edition = Edition();
        var jobs = Substitute.For<IJobStateStore>();
        jobs.TryReadResult(edition, out Arg.Any<JobResult?>()).Returns(call =>
        {
            call[1] = new JobResult([], [], 1, 0).WithSection(TodayPaperSnapshot.SectionName,
                Snapshot(Now.AddHours(-1), [Story("Kept story", "open")], lead: 0, curation: null));
            return true;
        });
        var user = UserWith(jobs, ("open", AccountDataUse.Unrestricted));
        var changes = Substitute.For<IOwnerChangePublisher>();
        var saves = 0;
        var commits = 0;

        // Act
        await Retention(changes).ScrubEditionsAsync(user, [edition], Now,
            (_, _) => { saves++; return Task.FromResult(true); }, () => { commits++; return Task.CompletedTask; }, default);

        // Assert
        Assert.Equal((0, 0), (saves, commits));
        changes.DidNotReceiveWithAnyArgs().Publish(default, default!);
    }

    private static TodayPaperRetention Retention(IOwnerChangePublisher changes) =>
        new(Substitute.For<IJobStateStore>(), changes, NullLogger<TodayPaperRetention>.Instance);

    private static JobState Edition() => new()
    {
        Id = Guid.NewGuid(), Status = WorkItemStatus.Completed, Kind = TodayPaperJobKinds.CurateTodayPaper, Result = "sealed"
    };

    private static PaperArticle Story(string title, string account) => new(title, "Text.") { SourceAccount = account };

    private static TodayPaperSnapshot Snapshot(DateTimeOffset preparedAt, PaperStory[] stories, int? lead, PaperCuration? curation) =>
        new(preparedAt, "UTC", null, [new(Descriptor, new(stories, []))],
            lead is { } index ? new(Descriptor.Id, index) : null, curation, []);

    private static string[] Titles(TodayPaperSnapshot snapshot) =>
        Assert.Single(snapshot.Sections).Content.Items.Cast<PaperArticle>().Select(story => story.Title).ToArray();

    private static ITayOsUser UserWith(params (string Alias, AccountDataUse Policy)[] accounts) => UserWith(null, accounts);

    private static ITayOsUser UserWith(IJobStateStore? jobs, params (string Alias, AccountDataUse Policy)[] accounts)
    {
        var features = new FeatureCollection();
        if (jobs is not null)
            features.Set(jobs);
        foreach (var (alias, policy) in accounts)
        {
            var account = Substitute.For<IConnectedAccount>();
            account.Features.Returns(new FeatureCollection { [typeof(AccountDataUse)] = policy });
            features.AddKeyed(alias, account);
        }
        var user = Substitute.For<ITayOsUser>();
        user.Id.Returns(Guid.NewGuid());
        user.Features.Returns(features);
        return user;
    }
}
