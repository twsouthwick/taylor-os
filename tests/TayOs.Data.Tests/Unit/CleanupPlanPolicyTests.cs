using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// Database-free cleanup plan construction and apply-time eligibility. Owner locks, grant and lease checks, queries
/// and the apply lifecycle are covered against PostgreSQL in <c>CleanupPlanStoreTests</c>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class CleanupPlanPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SuggestionsAreGroupedBySenderSubjectAndDestination()
    {
        var plan = Plan(CleanupPlanSource.Suggestions);

        CleanupPlanBuilder.AddSuggestions(plan, [
            Candidate("a", "news@x.test", "Weekly 1", MailSuggestion.Archive),
            Candidate("b", "news@x.test", "Weekly 2", MailSuggestion.Archive),
            Candidate("c", "news@x.test", "Weekly 3", MailSuggestion.Delete),
            Candidate("d", "news@x.test", "Weekly 4", MailSuggestion.Keep)]);

        Assert.Equal(["a", "b", "c"], plan.Items.Select(i => i.ProviderMessageId));
        Assert.Equal(plan.Items[0].GroupKey, plan.Items[1].GroupKey);
        Assert.NotEqual(plan.Items[0].GroupKey, plan.Items[2].GroupKey);
        Assert.Equal([CleanupGrouping.GmailArchive, CleanupGrouping.GmailArchive, CleanupGrouping.GmailTrash],
            plan.Items.Select(i => i.DestinationId));
        Assert.All(plan.Items, i => Assert.Equal((plan.OwnerId, plan.Id), (i.OwnerId, i.PlanId)));
    }

    [Fact]
    public void ASelectionKeepsOnlyEligibleMailOnceAndCountsTheRestAsDropped()
    {
        var plan = Plan(CleanupPlanSource.Agent);
        var eligible = Eligible("a", "b", "c");

        var dropped = CleanupPlanBuilder.AddSelected(plan, [
            new(MailSuggestion.Archive, "Old receipts", ["a", "unknown", "a"]),
            new(MailSuggestion.Keep, "Not a cleanup action", ["b"]),
            new(MailSuggestion.Delete, "  ", ["c", "a"])], eligible, null);

        Assert.Equal(4, dropped);
        Assert.Equal([("a", MailSuggestion.Archive, "Old receipts"), ("c", MailSuggestion.Delete, null)],
            plan.Items.Select(i => (i.ProviderMessageId, i.Action, i.Reason)));
        Assert.NotEqual(plan.Items[0].GroupKey, plan.Items[1].GroupKey);
        Assert.Equal(3, eligible.Count);
    }

    [Fact]
    public void ASelectionIsCappedAtTheMaximumPlanSize()
    {
        var ids = Enumerable.Range(0, CleanupPlanStore.MaxItems + 5).Select(i => $"m{i}").ToArray();
        var plan = Plan(CleanupPlanSource.Agent);

        var dropped = CleanupPlanBuilder.AddSelected(plan, [new(MailSuggestion.Archive, "", ids)], Eligible(ids), null);

        Assert.Equal((CleanupPlanStore.MaxItems, 5), (plan.Items.Count, dropped));
    }

    [Fact]
    public void ABriefingSelectionSkipsMailWhoseContentChangedSinceItWasRead()
    {
        var plan = Plan(CleanupPlanSource.Briefing);

        var dropped = CleanupPlanBuilder.AddSelected(plan, [new(MailSuggestion.Archive, "", ["a"]), new(MailSuggestion.Archive, "", ["b"])],
            Eligible("a", "b"), new Dictionary<string, int> { ["a"] = 0, ["b"] = 1 });

        Assert.Equal((1, "a"), (dropped, plan.Items.Single().ProviderMessageId));
    }

    public static TheoryData<string, string?> ApplyChecks => new()
    {
        { "missing", "No longer in the synced Inbox." },
        { "changed", "Changed since the preview." },
        { "handled", "Marked handled after the preview." },
        { "not-for-me", "Marked as not for you after the preview." },
        { "needs-you", "Now needs you." },
        { "stale", "The conversation needs to be checked again." },
        { "suggestion-changed", "The suggestion changed since the preview." },
        { "kept", "You chose to keep this sender." },
        { "near-kept", "Similar to mail you chose to keep." },
        { "unchanged", null },
    };

    [Theory]
    [MemberData(nameof(ApplyChecks))]
    public void ApplySkipsMailThatChangedSinceThePreview(string change, string? reason)
    {
        var plan = Plan(CleanupPlanSource.Suggestions);
        CleanupPlanBuilder.AddSuggestions(plan, [Candidate("a", "news@x.test", "Weekly", MailSuggestion.Archive)]);
        var current = new CleanupMessageState(0, null, MailCategory.None, MailSuggestion.Archive, false, false, false);
        CleanupMessageState? state = change switch
        {
            "missing" => null,
            "changed" => current with { ContentVersion = 1 },
            // Handled wins over every later check.
            "handled" => current with { HandledAtUtc = Now, Attention = MailCategory.Reply, Kept = true },
            "not-for-me" => current with { Attention = MailCategory.NotForMe },
            "needs-you" => current with { Attention = MailCategory.Reply },
            "stale" => current with { Stale = true, Kept = true },
            "suggestion-changed" => current with { Suggestion = MailSuggestion.Delete },
            "kept" => current with { Kept = true, NearKept = true },
            "near-kept" => current with { NearKept = true },
            _ => current
        };

        Assert.Equal(reason, CleanupEligibility.IneligibleReason(plan, plan.Items.Single(), state));
    }

    [Theory]
    [InlineData(nameof(CleanupPlanSource.Agent))]
    [InlineData(nameof(CleanupPlanSource.Briefing))]
    public void SelectedPlansIgnoreTheSuggestionButNeverAllowAnotherDestination(string source)
    {
        var plan = Plan(Enum.Parse<CleanupPlanSource>(source));
        CleanupPlanBuilder.AddSelected(plan, [new(MailSuggestion.Delete, "", ["a"])], Eligible("a"), null);
        var item = plan.Items.Single();
        var current = new CleanupMessageState(0, null, MailCategory.None, MailSuggestion.Keep, false, false, false);

        Assert.Null(CleanupEligibility.IneligibleReason(plan, item, current));
        Assert.Equal("You chose to keep this sender.", CleanupEligibility.IneligibleReason(plan, item, current with { Kept = true }));
        item.DestinationId = CleanupGrouping.GmailArchive;
        Assert.Equal("The destination isn't allowed.", CleanupEligibility.IneligibleReason(plan, item, current));
    }

    private static CleanupPlan Plan(CleanupPlanSource source) => CleanupPlanBuilder.NewPlan(Guid.NewGuid(), "personal", Guid.NewGuid(),
        ConnectedAccountProviders.Google, Guid.NewGuid(), Now, null, source);

    private static CleanupCandidate Candidate(string id, string sender, string subject, MailSuggestion? suggestion = null) =>
        new(id, 0, sender, sender, subject, Now, suggestion);

    private static Dictionary<string, CleanupCandidate> Eligible(params string[] ids) =>
        ids.ToDictionary(id => id, id => Candidate(id, $"{id}@x.test", id), StringComparer.Ordinal);
}
