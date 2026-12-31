using Microsoft.AspNetCore.Http.Features;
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

    private static PaperArticle Story(string title, string account) => new(title, "Text.") { SourceAccount = account };

    private static TodayPaperSnapshot Snapshot(DateTimeOffset preparedAt, PaperStory[] stories, int? lead, PaperCuration? curation) =>
        new(preparedAt, "UTC", null, [new(Descriptor, new(stories, []))],
            lead is { } index ? new(Descriptor.Id, index) : null, curation, []);

    private static string[] Titles(TodayPaperSnapshot snapshot) =>
        Assert.Single(snapshot.Sections).Content.Items.Cast<PaperArticle>().Select(story => story.Title).ToArray();

    private static ITayOsUser UserWith(params (string Alias, AccountDataUse Policy)[] accounts)
    {
        var features = new FeatureCollection();
        foreach (var (alias, policy) in accounts)
        {
            var account = Substitute.For<IConnectedAccount>();
            account.Features.Returns(new FeatureCollection { [typeof(AccountDataUse)] = policy });
            features.AddKeyed(alias, account);
        }
        var user = Substitute.For<ITayOsUser>();
        user.Features.Returns(features);
        return user;
    }
}
