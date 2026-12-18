using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CleanupGroupingTests
{
    [Theory]
    [InlineData("News <NEWS@Example.test>", "news@example.test")]
    [InlineData("\"Shop <x>\" <deals@shop.test>  ", "deals@shop.test")]
    [InlineData("plain@example.test", "plain@example.test")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void SenderKeyIsTheLastAddressLowercased(string? sender, string expected) =>
        Assert.Equal(expected, CleanupGrouping.SenderKey(sender));

    [Fact]
    public void RecurringSubjectsNormalizeToOneGroup()
    {
        Assert.Equal("your order # shipped", CleanupGrouping.NormalizeSubject("RE: Fwd: Your  order 1234 shipped"));
        Assert.Equal("your order # shipped", CleanupGrouping.NormalizeSubject("Your order 98 shipped"));
        Assert.Equal("", CleanupGrouping.NormalizeSubject(null));
        Assert.Equal(128, CleanupGrouping.NormalizeSubject(new string('a', 500)).Length);
        Assert.Equal(CleanupGrouping.GroupKey("a@x.test", "weekly", CleanupGrouping.GmailArchive),
            CleanupGrouping.GroupKey("a@x.test", "weekly", CleanupGrouping.GmailArchive));
        Assert.NotEqual(CleanupGrouping.GroupKey("a@x.test", "weekly", CleanupGrouping.GmailArchive),
            CleanupGrouping.GroupKey("a@x.test", "weekly", CleanupGrouping.GmailTrash));
    }

    [Theory]
    [InlineData(ConnectedAccountProviders.Graph, MailSuggestion.Archive, CleanupGrouping.OutlookArchive)]
    [InlineData(ConnectedAccountProviders.Graph, MailSuggestion.Delete, CleanupGrouping.OutlookDeletedItems)]
    [InlineData(ConnectedAccountProviders.Google, MailSuggestion.Archive, CleanupGrouping.GmailArchive)]
    [InlineData(ConnectedAccountProviders.Google, MailSuggestion.Delete, CleanupGrouping.GmailTrash)]
    [InlineData(ConnectedAccountProviders.Google, MailSuggestion.Keep, null)]
    [InlineData("synthetic", MailSuggestion.Delete, null)]
    public void OnlyArchiveAndRecoverableDeleteDestinationsExist(string provider, MailSuggestion suggestion, string? expected) =>
        Assert.Equal(expected, CleanupGrouping.Destination(provider, suggestion));

    [Fact]
    public void TheDigestBindsThePlanRevisionAndExactIncludedItems()
    {
        var plan = Guid.NewGuid();
        var revision = Guid.NewGuid();
        CleanupPlanItem[] items = [Item("b", 1, CleanupGrouping.GmailTrash), Item("a", 1, CleanupGrouping.GmailArchive)];
        var digest = CleanupGrouping.Digest(plan, revision, items);

        Assert.Equal(digest, CleanupGrouping.Digest(plan, revision, items.Reverse()));
        Assert.Equal(digest, CleanupGrouping.Digest(plan, revision, [.. items, Item("c", 1, CleanupGrouping.GmailTrash, excluded: true)]));
        Assert.NotEqual(digest, CleanupGrouping.Digest(Guid.NewGuid(), revision, items));
        Assert.NotEqual(digest, CleanupGrouping.Digest(plan, Guid.NewGuid(), items));
        Assert.NotEqual(digest, CleanupGrouping.Digest(plan, revision, [items[0]]));
        Assert.NotEqual(digest, CleanupGrouping.Digest(plan, revision, [items[0], Item("a", 2, CleanupGrouping.GmailArchive)]));
        Assert.NotEqual(digest, CleanupGrouping.Digest(plan, revision, [items[0], Item("a", 1, CleanupGrouping.GmailTrash)]));
    }

    [Fact]
    public void SimilarGroupsJoinTheirAnchorWithoutChainingOrCrossingDestinations()
    {
        CleanupPlanItem[] items =
        [
            Grouped("a1", "invoices", CleanupGrouping.GmailArchive), Grouped("a2", "invoices", CleanupGrouping.GmailArchive),
            Grouped("b1", "billing", CleanupGrouping.GmailArchive),
            // Close to b1 only, so it must not chain onto the invoices group through b1.
            Grouped("c1", "receipts", CleanupGrouping.GmailArchive),
            // Same meaning as the invoices but a different destination, so it stays apart.
            Grouped("d1", "trash", CleanupGrouping.GmailTrash),
            Grouped("e1", "unindexed", CleanupGrouping.GmailArchive)
        ];
        var vectors = new Dictionary<string, float[]>
        {
            ["a1"] = [1, 0, 0], ["a2"] = [1, 0.1f, 0], ["b1"] = [0.95f, 0.3f, 0], ["c1"] = [0.819f, 0.574f, 0], ["d1"] = [1, 0, 0]
        };

        CleanupGrouping.JoinSimilarGroups(items, vectors, 0.9);

        Assert.Equal(["a1", "a2", "b1"], items.Where(i => i.GroupKey == "invoices").Select(i => i.ProviderMessageId));
        Assert.Equal([null, null], items.Take(2).Select(i => i.Similarity));
        Assert.InRange(items[2].Similarity!.Value, 0.9, 1);
        Assert.Equal(("receipts", "trash", "unindexed"), (items[3].GroupKey, items[4].GroupKey, items[5].GroupKey));
        Assert.All(items.Skip(3), i => Assert.Null(i.Similarity));
    }

    [Fact]
    public void CosineSimilarityRejectsVectorsThatCantBeCompared()
    {
        Assert.Equal(1, CleanupGrouping.CosineSimilarity([2, 0], [5, 0])!.Value, 6);
        Assert.Equal(0, CleanupGrouping.CosineSimilarity([1, 0], [0, 1])!.Value, 6);
        Assert.Null(CleanupGrouping.CosineSimilarity([1, 0], [1, 0, 0]));
        Assert.Null(CleanupGrouping.CosineSimilarity([0, 0], [1, 0]));
    }

    [Fact]
    public void TheMatchReasonExplainsExactAndMeaningMatches()
    {
        Assert.Equal("Same sender, subject pattern and destination.", CleanupGrouping.MatchReason(3, 0, null));
        Assert.Equal("2 share the sender and subject pattern; 1 more is similar in meaning (at least 89% similar).",
            CleanupGrouping.MatchReason(2, 1, 0.8999));
    }

    [Fact]
    public void AGroupIsNamedAfterItsExactPatternAnchorAndExplainsItsMatches()
    {
        var anchor = Grouped("a1", "invoices", CleanupGrouping.GmailArchive);
        var joined = Grouped("b1", "invoices", CleanupGrouping.GmailArchive);
        anchor.Sender = "Billing <billing@example.test>";
        joined.Sender = "Payments <pay@example.test>";
        joined.ReceivedAtUtc = anchor.ReceivedAtUtc.AddDays(1);
        joined.Similarity = 0.92;
        var plan = new CleanupPlan { Status = CleanupPlanStatus.Prepared, ExpiresAtUtc = DateTimeOffset.MaxValue, Items = [anchor, joined] };

        var group = Assert.Single(CleanupPlanStore.View(plan, DateTimeOffset.UnixEpoch).Groups);

        Assert.Equal(anchor.Sender, group.Sender);
        Assert.Equal(CleanupGrouping.MatchReason(1, 1, 0.92), group.MatchReason);

        // Once the anchor is protected, the group counts, names and explains only what's still selected.
        anchor.Excluded = true;
        group = Assert.Single(CleanupPlanStore.View(plan, DateTimeOffset.UnixEpoch).Groups);
        Assert.Equal((1, false, joined.Sender), (group.Count, group.Excluded, group.Sender));
        Assert.Equal("Similar in meaning to mail grouped here (at least 92% similar).", group.MatchReason);
    }

    private static CleanupPlanItem Grouped(string id, string groupKey, string destination) => new()
    {
        ProviderMessageId = id, GroupKey = groupKey, DestinationId = destination, ReceivedAtUtc = DateTimeOffset.UnixEpoch
    };

    private static CleanupPlanItem Item(string id, int version, string destination, bool excluded = false) => new()
    {
        ProviderMessageId = id, ContentVersion = version, DestinationId = destination, Excluded = excluded
    };
}
