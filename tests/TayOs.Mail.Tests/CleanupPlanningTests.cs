using TayOs.Accounts;
using TayOs.Models;
using Xunit;
using static TayOs.Mail.Tests.CleanupJobs;
using static TayOs.Mail.Tests.MailTestHost;

namespace TayOs.Mail.Tests;

/// <summary>
/// How a cleanup preview job plans the classifier's suggestions before the store rechecks and saves them. The store's
/// eligibility, keep rules and learned-vector protection are proven on PostgreSQL.
/// </summary>
[Trait("Category", "Unit")]
public sealed class CleanupPlanningTests
{
    private const ConnectedAccountAccess CanMove = ConnectedAccountAccess.MailRead | ConnectedAccountAccess.MailWrite;

    [Fact]
    public async Task APreviewGroupsMailBySenderSubjectPatternDestinationAndFolder()
    {
        // Arrange
        await using var test = await CreateAsync(access: CanMove);
        test.Cleanup.Suggest("o1", "Shop <orders@shop.test>", "Your order #123 shipped");
        test.Cleanup.Suggest("o2", "ORDERS@shop.test", "RE: Your order #4567 shipped");
        test.Cleanup.Suggest("o3", "orders@shop.test", "Your order #89 shipped", folderId: "promotions");
        test.Cleanup.Suggest("o4", "orders@shop.test", "Your order #90 shipped", MailSuggestion.Delete);
        test.Cleanup.Suggest("n1", "news@example.test", "Your order #91 shipped");
        var preview = Guid.NewGuid();

        // Act
        await test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, preview);

        // Assert
        var plan = (await test.Mail.CleanupPlans.GetAsync(preview, default))!;
        Assert.Equal(4, plan.Groups.Count);
        var orders = Assert.Single(plan.Groups, g => g.Count == 2);
        Assert.Equal(("ORDERS@shop.test", "RE: Your order #4567 shipped", "archive"), (orders.Sender, orders.Subject, orders.DestinationId));
        Assert.Equal(5, plan.Included);
    }

    [Fact]
    public async Task OnlyTheOldestTwoHundredMessagesArePlannedAndTheRestWaitForTheNextPreview()
    {
        // Arrange
        await using var test = await CreateAsync(access: CanMove);
        for (var i = 0; i < 203; i++)
            test.Cleanup.Suggest($"m{i:000}");
        var preview = Guid.NewGuid();

        // Act
        var outcome = await test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, preview);

        // Assert
        var plan = (await test.Mail.CleanupPlans.GetAsync(preview, default))!;
        Assert.Equal((200, 3), (plan.Included, plan.Omitted));
        Assert.EndsWith(" 3 more wait for the next preview.", Assert.Single(outcome.Result.Summaries).Value, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, new[] { 3, 1, 1, 1 })]
    [InlineData(false, new[] { 2, 1, 1, 1, 1 })]
    public async Task SimilarMailJoinsAGroupWithTheSameDestinationOnlyWhenTheSemanticIndexIsConfigured(bool semantic, int[] counts)
    {
        // Arrange
        await using var test = await CreateAsync(access: CanMove, embeddings: semantic);
        test.Cleanup.Suggest("a1", "digest@example.test", "Weekly digest", vector: [1, 0, 0]);
        test.Cleanup.Suggest("a2", "digest@example.test", "Weekly digest", vector: [1, 0, 0]);
        test.Cleanup.Suggest("b1", "tech@example.test", "Tech roundup", vector: [0.99f, 0.1f, 0]);
        test.Cleanup.Suggest("c1", "billing@example.test", "Invoice", vector: [0, 1, 0]);
        test.Cleanup.Suggest("d1", "deals@example.test", "Sale", MailSuggestion.Delete, vector: [1, 0, 0]);
        test.Cleanup.Suggest("e1", "other@example.test", "Other news");
        var preview = Guid.NewGuid();

        // Act
        await test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, preview);

        // Assert
        var plan = (await test.Mail.CleanupPlans.GetAsync(preview, default))!;
        Assert.Equal(counts, plan.Groups.Select(g => g.Count));
        Assert.Equal(("digest@example.test", "archive"), (plan.Groups[0].Sender, plan.Groups[0].DestinationId));
    }

    [Fact]
    public async Task MailThatChangesOrIsHandledBeforeThePreviewIsSavedIsLeftOut()
    {
        // Arrange
        await using var test = await CreateAsync(access: CanMove);
        test.Cleanup.Suggest("n1");
        test.Cleanup.Suggest("n2");
        test.Cleanup.Suggest("n3");
        test.Cleanup.BeforeSave = () =>
        {
            test.Cleanup.Change("n2");
            test.Cleanup.MakeIneligible("n3");
        };
        var preview = Guid.NewGuid();

        // Act
        var outcome = await test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, preview);

        // Assert
        Assert.Equal(1, (await test.Mail.CleanupPlans.GetAsync(preview, default))!.Included);
        Assert.Equal("1 messages in 1 groups: 1 × archive.", Assert.Single(outcome.Result.Summaries).Value);
    }

    [Fact]
    public async Task ARetriedPreviewReturnsThePlanItAlreadySavedWithoutAddingNewMail()
    {
        // Arrange
        await using var test = await CreateAsync(access: CanMove);
        test.Cleanup.Suggest("n1");
        var preview = Guid.NewGuid();
        await test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, preview);
        test.Cleanup.Suggest("n2");

        // Act
        var outcome = await test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, preview);

        // Assert
        Assert.Equal(1, (await test.Mail.CleanupPlans.GetAsync(preview, default))!.Included);
        Assert.Equal("1 messages in 1 groups: 1 × archive.", Assert.Single(outcome.Result.Summaries).Value);
    }
}
