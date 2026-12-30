using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;
using static TayOs.Mail.Tests.CleanupJobs;
using static TayOs.Mail.Tests.MailTestHost;

namespace TayOs.Mail.Tests;

[Trait("Category", "Unit")]
public sealed class CleanupJobTests
{
    private const ConnectedAccountAccess CanMove = ConnectedAccountAccess.MailRead | ConnectedAccountAccess.MailWrite;
    private static readonly Uri Endpoint = new("https://lists.example.test/unsubscribe?token=encoded");

    [Fact]
    public async Task APreviewNeedsMoveAccessAndSavesNothingWithoutIt()
    {
        // Arrange
        var mover = new ScriptedMover();
        await using var test = await CreateAsync(access: ConnectedAccountAccess.MailRead, mover: mover);
        test.Cleanup.Suggest("n1");
        var preview = Guid.NewGuid();

        // Act
        var failure = await Assert.ThrowsAsync<JobFailedException>(() =>
            test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, preview));

        // Assert
        Assert.Equal("cleanup_not_enabled", failure.ErrorCode);
        Assert.Null(await test.Mail.CleanupPlans.GetAsync(preview, default));
        Assert.Empty(mover.Sent);
    }

    [Fact]
    public async Task APreviewSummarizesTheSavedGroupsAndChangesNoMail()
    {
        // Arrange
        var mover = new ScriptedMover();
        await using var test = await CreateAsync(access: CanMove, mover: mover);
        test.Cleanup.Suggest("n1");
        test.Cleanup.Suggest("n2");
        test.Cleanup.Suggest("p1", "deals@example.test", "Sale", MailSuggestion.Delete);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, Guid.NewGuid());

        // Assert
        Assert.Equal("Preview ready. Review and confirm it in Mail before it expires; nothing was changed.", outcome.Message);
        Assert.Equal("3 messages in 2 groups: 2 × archive, 1 × trash.", Assert.Single(outcome.Result.Summaries).Value);
        Assert.Empty(mover.Sent);
    }

    [Fact]
    public async Task APreviewIsRetriedWhenTheAccountReconnectsWhileItIsPrepared()
    {
        // Arrange
        await using var test = await CreateAsync(access: CanMove);
        test.Cleanup.Suggest("n1");
        test.Cleanup.Grant = Guid.NewGuid();
        var preview = Guid.NewGuid();

        // Act
        var failure = await Assert.ThrowsAsync<TransientJobException>(() =>
            test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, preview));

        // Assert
        Assert.Equal("connection_changed", failure.ErrorCode);
        Assert.Null(await test.Mail.CleanupPlans.GetAsync(preview, default));
    }

    [Fact]
    public async Task APreviewSavesVerifiedUnsubscribeChecksWithoutChoosingThem()
    {
        // Arrange
        var verifier = new ScriptedVerifier(_ => new(OneClickUnsubscribeStatus.Available, Endpoint, "news.example.test"));
        await using var test = await CreateAsync(access: CanMove, raw: Substitute.For<IRawMessageFeature>(), verifier: verifier);
        test.Cleanup.Suggest("p1", suggestion: MailSuggestion.Delete);
        test.Cleanup.Suggest("n1");
        var preview = Guid.NewGuid();

        // Act
        var outcome = await test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, preview);

        // Assert
        var plan = Assert.IsType<CleanupPlanView>(await test.Mail.CleanupPlans.GetAsync(preview, default));
        Assert.Equal(new CleanupUnsubscribeView(OneClickUnsubscribeStatus.Available, "news.example.test", false, null),
            plan.Groups.Single(g => g.DestinationId == "trash").Unsubscribe);
        Assert.Null(plan.Groups.Single(g => g.DestinationId == "archive").Unsubscribe);
        Assert.Equal(0, plan.UnsubscribeSelected);
        AssertNoEndpoint(outcome.Result.Summaries, outcome.Message);
    }

    [Fact]
    public async Task AReconnectDuringTheUnsubscribeCheckLeavesTheGroupUnchecked()
    {
        // Arrange
        var verifier = new ScriptedVerifier(_ => new(OneClickUnsubscribeStatus.Available, Endpoint, "news.example.test"));
        await using var test = await CreateAsync(access: CanMove, raw: Substitute.For<IRawMessageFeature>(), verifier: verifier);
        verifier.BeforeRead = () => test.Cleanup.Grant = Guid.NewGuid();
        test.Cleanup.Suggest("p1", suggestion: MailSuggestion.Delete);
        var preview = Guid.NewGuid();

        // Act
        await test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, preview);

        // Assert
        var plan = Assert.IsType<CleanupPlanView>(await test.Mail.CleanupPlans.GetAsync(preview, default));
        Assert.Null(Assert.Single(plan.Groups).Unsubscribe);
    }

    [Fact]
    public async Task ApplyMovesEachConfirmedMessageOnceAndReportsPartialResults()
    {
        // Arrange
        var mover = new ScriptedMover { Results = { ["p1"] = CleanupWriteResult.Failed } };
        await using var test = await CreateAsync(access: CanMove, mover: mover);
        test.Cleanup.Suggest("n1");
        test.Cleanup.Suggest("n2");
        test.Cleanup.Suggest("p1", suggestion: MailSuggestion.Delete);
        var (plan, apply) = await ConfirmAsync(test);
        test.Cleanup.MakeIneligible("n2");

        // Act
        var outcome = await test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, apply);

        // Assert
        Assert.Equal("Moved 1, skipped 1, failed 1. Nothing was sent or permanently deleted.", outcome.Message);
        Assert.Equal([("n1", "archive"), ("p1", "trash")], mover.Sent);
        var finished = Assert.IsType<CleanupPlanView>(await test.Mail.CleanupPlans.GetAsync(plan.Id, default));
        Assert.Equal(CleanupPlanStatus.Applied, finished.Status);
        Assert.Equal((1, 1, 0), finished.Groups.Single(g => g.DestinationId == "archive") is var news ? (news.Moved, news.Skipped, news.Failed) : default);
        Assert.Equal([MailChangeTopics.Inbox(Alias)], test.Published.Where(p => p.Owner == test.OwnerId).Select(p => p.Topic));
        Assert.Equal(1, outcome.Result.SuccessfulSteps);
    }

    [Fact]
    public async Task ApplyRunsOnlyAPlanItsOwnJobConfirmed()
    {
        // Arrange
        var mover = new ScriptedMover();
        await using var test = await CreateAsync(access: CanMove, mover: mover);
        test.Cleanup.Suggest("n1");
        await ConfirmAsync(test);

        // Act
        var failure = await Assert.ThrowsAsync<JobFailedException>(() =>
            test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, Guid.NewGuid()));

        // Assert
        Assert.Equal("not_confirmed", failure.ErrorCode);
        Assert.Empty(mover.Sent);
    }

    [Fact]
    public async Task AReconnectAfterConfirmationExpiresThePlanBeforeAnythingMoves()
    {
        // Arrange
        var mover = new ScriptedMover();
        await using var test = await CreateAsync(access: CanMove, mover: mover);
        test.Cleanup.Suggest("n1");
        var (plan, apply) = await ConfirmAsync(test);
        test.Cleanup.Grant = Guid.NewGuid();

        // Act
        var failure = await Assert.ThrowsAsync<JobFailedException>(() =>
            test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, apply));

        // Assert
        Assert.Equal("connection_changed", failure.ErrorCode);
        Assert.Equal(CleanupPlanStatus.Expired, (await test.Mail.CleanupPlans.GetAsync(plan.Id, default))!.Status);
        Assert.Empty(mover.Sent);
    }

    [Fact]
    public async Task MailTheOwnerHandlesDuringTheRunIsSkippedBeforeItsWriteIsSent()
    {
        // Arrange
        var mover = new ScriptedMover();
        await using var test = await CreateAsync(access: CanMove, mover: mover);
        mover.BeforeAuthorize = id =>
        {
            if (id == "n1")
                test.Cleanup.MakeIneligible("n2");
        };
        test.Cleanup.Suggest("n1");
        test.Cleanup.Suggest("n2");
        var (_, apply) = await ConfirmAsync(test);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, apply);

        // Assert
        Assert.Equal([("n1", "archive")], mover.Sent);
        Assert.Equal("Moved 1, skipped 1, failed 0. Nothing was sent or permanently deleted.", outcome.Message);
    }

    [Theory]
    [InlineData(CleanupWriteResult.Unknown, "The provider didn't confirm a move.", 0, 1)]
    [InlineData(CleanupWriteResult.Throttled, "The provider asked Taylor OS to slow down.", 1, 0)]
    [InlineData(CleanupWriteResult.ReconnectRequired, "Reconnect the account", 1, 0)]
    public async Task AWriteThatCantSafelyContinueStopsTheRunAndLeavesTheRestUntouched(CleanupWriteResult result, string reason,
        int failed, int unknown)
    {
        // Arrange
        var mover = new ScriptedMover { Results = { ["n1"] = result } };
        await using var test = await CreateAsync(access: CanMove, mover: mover);
        test.Cleanup.Suggest("n1");
        test.Cleanup.Suggest("p1", suggestion: MailSuggestion.Delete);
        var (plan, apply) = await ConfirmAsync(test);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, apply);

        // Assert
        Assert.StartsWith("Cleanup stopped early: " + reason, outcome.Message, StringComparison.Ordinal);
        Assert.Equal([("n1", "archive")], mover.Sent);
        var groups = (await test.Mail.CleanupPlans.GetAsync(plan.Id, default))!.Groups;
        Assert.Equal((0, failed, unknown), groups.Single(g => g.DestinationId == "archive") is var news ? (news.Moved, news.Failed, news.Unknown) : default);
        Assert.Equal(1, groups.Single(g => g.DestinationId == "trash").Skipped);
        Assert.True(outcome.Result.FailedSteps > 0);
    }

    [Fact]
    public async Task AReconnectDuringTokenRenewalStopsTheRetriedWrite()
    {
        // Arrange
        var mover = new ScriptedMover { RejectFirstToken = true };
        await using var test = await CreateAsync(access: CanMove, mover: mover);
        mover.BeforeRetry = () => test.Cleanup.Grant = Guid.NewGuid();
        test.Cleanup.Suggest("n1");
        test.Cleanup.Suggest("n2");
        var (plan, apply) = await ConfirmAsync(test);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, apply);

        // Assert
        Assert.Empty(mover.Sent);
        Assert.StartsWith("Cleanup stopped early: The account changed during cleanup.", outcome.Message, StringComparison.Ordinal);
        var news = Assert.Single((await test.Mail.CleanupPlans.GetAsync(plan.Id, default))!.Groups);
        Assert.Equal((0, 1, 1), (news.Moved, news.Skipped, news.Failed));
    }

    [Theory]
    [InlineData(AccountProviderFailure.ConnectionChanged, "The account changed during cleanup.")]
    [InlineData(AccountProviderFailure.ReconnectRequired, "Reconnect the account")]
    public async Task ATokenRenewalFailureStopsTheRunBeforeAnyWrite(AccountProviderFailure failure, string reason)
    {
        // Arrange
        var mover = new ScriptedMover { RenewalFailure = new AccountProviderException(failure) };
        await using var test = await CreateAsync(access: CanMove, mover: mover);
        test.Cleanup.Suggest("n1");
        var (_, apply) = await ConfirmAsync(test);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, apply);

        // Assert
        Assert.StartsWith("Cleanup stopped early: " + reason, outcome.Message, StringComparison.Ordinal);
        Assert.Empty(mover.Sent);
    }

    [Fact]
    public async Task AConfirmedCleanupStopsBeforeAnyWriteWhenTheAccountBindsNoMoveFeature()
    {
        // Arrange
        await using var test = await CreateAsync(access: CanMove);
        test.Cleanup.Suggest("n1");
        test.Cleanup.Suggest("n2");
        var (plan, apply) = await ConfirmAsync(test);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, apply);

        // Assert
        Assert.Contains("Reconnect the account and enable cleanup again", outcome.Message, StringComparison.Ordinal);
        var finished = Assert.IsType<CleanupPlanView>(await test.Mail.CleanupPlans.GetAsync(plan.Id, default));
        Assert.All(finished.Groups.Where(group => !group.Excluded), group => Assert.Equal((0, 0), (group.Moved, group.Unknown)));
        Assert.Equal(2, plan.Included);
    }

    [Fact]
    public async Task AnApprovedUnsubscribeIsSentOnceBeforeItsMessageMovesAndItsAddressIsNeverShown()
    {
        // Arrange
        var mover = new ScriptedMover();
        var sender = new RecordingUnsubscribeSender();
        await using var test = await CreateUnsubscribeAsync(mover, sender);
        var (plan, apply) = await ConfirmAsync(test, approve: true);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, apply);

        // Assert
        Assert.Equal([Endpoint], sender.Sent);
        Assert.Equal([("p1", "trash")], mover.Sent);
        Assert.Contains("Unsubscribe: 1 of 1 succeeded.", outcome.Message, StringComparison.Ordinal);
        Assert.Contains("No email was sent or permanently deleted.", outcome.Message, StringComparison.Ordinal);
        Assert.Contains(outcome.Result.Summaries, s => s.Value.EndsWith("One-click unsubscribe (news.example.test): succeeded",
            StringComparison.Ordinal));
        Assert.Equal(CleanupUnsubscribeOutcome.Succeeded,
            (await test.Mail.CleanupPlans.GetAsync(plan.Id, default))!.Groups.Single().Unsubscribe!.Outcome);
        Assert.Contains(test.Checkpoints, c => c.Receipt);
        AssertNoEndpoint(outcome.Result.Summaries, outcome.Message);
        Assert.All(test.Checkpoints, c => AssertNoEndpoint(c.Result.Summaries, c.Message));
    }

    [Fact]
    public async Task AnUnsubscribeTheOwnerDidntApproveIsNeverSent()
    {
        // Arrange
        var mover = new ScriptedMover();
        var sender = new RecordingUnsubscribeSender();
        await using var test = await CreateUnsubscribeAsync(mover, sender);
        var (_, apply) = await ConfirmAsync(test, approve: false);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, apply);

        // Assert
        Assert.Empty(sender.Sent);
        Assert.Equal([("p1", "trash")], mover.Sent);
        Assert.Equal("Moved 1, skipped 0, failed 0. Nothing was sent or permanently deleted.", outcome.Message);
    }

    [Fact]
    public async Task AnUnsignedMessageIsNotOfferedSoNoRequestIsSent()
    {
        // Arrange
        var sender = new RecordingUnsubscribeSender();
        var verifier = new ScriptedVerifier(_ => OneClickUnsubscribeResult.Unavailable(OneClickUnsubscribeStatus.NotSigned));
        await using var test = await CreateAsync(access: CanMove, mover: new ScriptedMover(), raw: Substitute.For<IRawMessageFeature>(),
            verifier: verifier, sender: sender);
        test.Cleanup.Suggest("p1", suggestion: MailSuggestion.Delete);
        var preview = Guid.NewGuid();
        await test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, preview);
        var plan = (await test.Mail.CleanupPlans.GetAsync(preview, default))!;

        // Act
        var chosen = await test.Mail.CleanupPlans.SetUnsubscribeSelectedAsync(Alias, preview, plan.Groups[0].Key, true, default);

        // Assert
        Assert.Null(chosen);
        Assert.Equal((OneClickUnsubscribeStatus.NotSigned, null), (plan.Groups[0].Unsubscribe!.Status, plan.Groups[0].Unsubscribe!.Domain));
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public async Task AConfirmedPreviewThatExpiresBeforeTheRequestSendsNothing()
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        var mover = new ScriptedMover();
        var sender = new RecordingUnsubscribeSender();
        await using var test = await CreateUnsubscribeAsync(mover, sender, clock);
        var (plan, apply) = await ConfirmAsync(test, approve: true);
        clock.Advance(TimeSpan.FromMinutes(11));

        // Act
        var outcome = await test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, apply);

        // Assert
        Assert.Empty(sender.Sent);
        Assert.Contains("Unsubscribe: 0 of 1 succeeded.", outcome.Message, StringComparison.Ordinal);
        Assert.Equal(CleanupUnsubscribeOutcome.Skipped,
            (await test.Mail.CleanupPlans.GetAsync(plan.Id, default))!.Groups.Single().Unsubscribe!.Outcome);
    }

    [Fact]
    public async Task ACancelledUnsubscribeIsRecordedAsUnknownWithoutItsAddressAndItsMessageIsntMoved()
    {
        // Arrange
        using var cancel = new CancellationTokenSource();
        var mover = new ScriptedMover();
        var sender = new RecordingUnsubscribeSender(async ct =>
        {
            await cancel.CancelAsync();
            ct.ThrowIfCancellationRequested();
            return CleanupUnsubscribeOutcome.Succeeded;
        });
        await using var test = await CreateUnsubscribeAsync(mover, sender);
        var (plan, apply) = await ConfirmAsync(test, approve: true);

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, apply, cancel.Token));

        // Assert
        Assert.Single(sender.Sent);
        Assert.Empty(mover.Sent);
        Assert.Equal(CleanupUnsubscribeOutcome.Attempting,
            (await test.Mail.CleanupPlans.GetAsync(plan.Id, default))!.Groups.Single().Unsubscribe!.Outcome);
        var receipt = test.Checkpoints.Last(c => c.Receipt);
        Assert.Contains(receipt.Result.Summaries, s => s.Value.EndsWith("One-click unsubscribe (news.example.test): unknown",
            StringComparison.Ordinal));
        Assert.All(test.Checkpoints, c => AssertNoEndpoint(c.Result.Summaries, c.Message));
    }

    [Fact]
    public async Task AReconnectAtTheReceiptCheckpointPreventsTheUnsubscribeRequest()
    {
        // Arrange
        var mover = new ScriptedMover();
        var sender = new RecordingUnsubscribeSender();
        await using var test = await CreateUnsubscribeAsync(mover, sender);
        var (plan, apply) = await ConfirmAsync(test, approve: true);
        test.Cleanup.BeforeAuthorizeSend = () => test.Cleanup.Grant = Guid.NewGuid();

        // Act
        var outcome = await test.RunAsync(MailJobKinds.ApplyCleanupPlan, Payload, apply);

        // Assert
        Assert.Empty(sender.Sent);
        Assert.Empty(mover.Sent);
        Assert.Contains("account changed", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CleanupUnsubscribeOutcome.Skipped,
            (await test.Mail.CleanupPlans.GetAsync(plan.Id, default))!.Groups.Single().Unsubscribe!.Outcome);
    }

    private static async Task<MailTestHost> CreateUnsubscribeAsync(ScriptedMover mover, RecordingUnsubscribeSender sender,
        TimeProvider? time = null)
    {
        var verifier = new ScriptedVerifier(_ => new(OneClickUnsubscribeStatus.Available, Endpoint, "news.example.test"));
        var test = await CreateAsync(access: CanMove, mover: mover, raw: Substitute.For<IRawMessageFeature>(), verifier: verifier,
            sender: sender, time: time);
        test.Cleanup.Suggest("p1", "deals@example.test", "Sale", MailSuggestion.Delete);
        return test;
    }

    // Builds a preview through its job, optionally approves its unsubscribe, and confirms it for a new apply job.
    private static async Task<(CleanupPlanView Plan, Guid ApplyJob)> ConfirmAsync(MailTestHost test, bool approve = false)
    {
        var preview = Guid.NewGuid();
        await test.RunAsync(MailJobKinds.BuildCleanupPreview, Payload, preview);
        var plan = (await test.Mail.CleanupPlans.GetAsync(preview, default))!;
        if (approve)
            plan = (await test.Mail.CleanupPlans.SetUnsubscribeSelectedAsync(Alias, preview, plan.Groups[0].Key, true, default))!;
        var apply = Guid.NewGuid();
        test.Cleanup.Confirm(preview, apply);
        return (plan, apply);
    }
}
