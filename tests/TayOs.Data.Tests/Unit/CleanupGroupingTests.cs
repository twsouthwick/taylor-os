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

    private static CleanupPlanItem Item(string id, int version, string destination, bool excluded = false) => new()
    {
        ProviderMessageId = id, ContentVersion = version, DestinationId = destination, Excluded = excluded
    };
}
