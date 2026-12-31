using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.CleanupScenarioTests;

namespace TayOs.Tests;

/// <summary>
/// Verified one-click unsubscribe through <c>AddMail()</c>: a preview checks the DKIM signature of synthetic raw mail with
/// fake DNS, the owner opts in per group, and apply sends at most one POST to a fake transport. No real mailbox, DNS or
/// unsubscribe endpoint is used.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class CleanupUnsubscribeScenarioTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task AVerifiedUnsubscribeIsSentOnceOnlyAfterTheOwnerApprovesIt()
    {
        // Arrange
        var transport = new Transport();
        await using var test = await CreateAsync(transport);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);

        // Act
        var plan = await PreviewAsync(test, alias);
        var promo = Promo(plan);
        // Choosing it changes the digest, so the earlier confirmation no longer applies; an unavailable group can't be chosen.
        var unavailable = await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, plan.Groups.First(g => g != promo).Key, true, default);
        var selected = Assert.IsType<CleanupPlanView>(await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default));
        var earlierDigest = await Record.ExceptionAsync(() => test.Orchestrator.QueueAsync(Apply(alias, plan, plan.Digest)));
        var sentBeforeApply = transport.Targets.Count;
        var outcome = await RunApplyAsync(test, alias, selected, selected.Digest);
        var applied = Assert.IsType<CleanupPlanView>(await Plans(test).GetAsync(plan.Id, default));
        // Confirming again returns the finished job, so nothing is sent twice.
        var replay = await test.Orchestrator.QueueAsync(Apply(alias, selected, selected.Digest));

        // Assert
        Assert.Equal(new CleanupUnsubscribeView(OneClickUnsubscribeStatus.Available, SyntheticDkim.Domain, false, null), promo.Unsubscribe);
        Assert.All(plan.Groups.Where(g => g != promo), g => Assert.Null(g.Unsubscribe));
        Assert.Equal(0, plan.UnsubscribeSelected);
        Assert.Null(unavailable);
        Assert.NotEqual(plan.Digest, selected.Digest);
        Assert.Equal(1, selected.UnsubscribeSelected);
        Assert.IsType<InvalidOperationException>(earlierDigest);
        Assert.Equal(0, sentBeforeApply);
        Assert.Equal(new Uri(SyntheticDkim.Endpoint), Assert.Single(transport.Targets));
        Assert.Contains("Unsubscribe: 1 of 1 succeeded", outcome.Message);
        Assert.Contains(("p1", GmailCleanupDestination.Trash), test.Provider.AttemptedWrites.Select(w => (w.MessageId, w.Destination)));
        Assert.Equal(CleanupUnsubscribeOutcome.Succeeded, Promo(applied).Unsubscribe!.Outcome);
        AssertNoEndpoint(outcome.Result.Summaries);
        Assert.Contains(outcome.Result.Summaries, s => s.Value.Contains($"One-click unsubscribe ({SyntheticDkim.Domain}): succeeded", StringComparison.Ordinal));
        Assert.Equal(WorkItemStatus.Completed, replay.Status);
    }

    [PostgresTheory]
    [InlineData("not chosen")]
    [InlineData("chosen by another owner")]
    [InlineData("chosen, then its group skipped")]
    [InlineData("chosen, then the preview expired")]
    [InlineData("chosen, then its carrier's sender kept")]
    public async Task NoRequestIsSentUnlessTheOwnerChoseItForACurrentPreviewWhoseCarrierStillMoves(string state)
    {
        // Arrange
        var transport = new Transport();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var test = await CreateAsync(transport, clock);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plan = await PreviewAsync(test, alias);
        var promo = Promo(plan);
        var plans = Plans(test);
        CleanupPlanView? confirmed = plan;
        CleanupPlanView? chosen = plan;
        CleanupPlanView? rejected = null;
        var kept = true;
        switch (state)
        {
            case "chosen by another owner":
                rejected = await test.Bob.Mail.CleanupPlans.SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default);
                break;
            case "chosen, then its group skipped":
                chosen = await plans.SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default);
                confirmed = await plans.ExcludeGroupAsync(plan.Id, promo.Key, false, default);
                // A skipped group can't be chosen again.
                rejected = await plans.SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default);
                break;
            case "chosen, then the preview expired":
                confirmed = await plans.SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default);
                break;
            case "chosen, then its carrier's sender kept":
                chosen = await plans.SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default);
                await using (var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(test.OwnerId))
                {
                    await db.Database.ExecuteSqlAsync(
                        $"UPDATE mail.cleanup_plan_items SET \"GroupKey\" = {promo.Key} WHERE \"PlanId\" = {plan.Id} AND \"ProviderMessageId\" = 'n1'");
                }
                kept = await plans.KeepSenderAsync(alias, "p1", default);
                confirmed = await plans.GetAsync(plan.Id, default);
                // Once its carrier's sender is kept, the group can't be chosen again.
                rejected = await plans.SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default);
                break;
        }
        var job = await test.Orchestrator.QueueAsync(Apply(alias, plan, confirmed!.Digest));
        if (state == "chosen, then the preview expired")
            clock.Advance(TimeSpan.FromMinutes(11));

        // Act
        var outcome = await test.RunAsync(Guid.Parse(job.Id));

        // Assert
        Assert.NotNull(chosen);
        Assert.NotNull(confirmed);
        Assert.True(kept);
        Assert.Null(rejected);
        if (state == "chosen, then its group skipped")
            Assert.Equal(0, confirmed.UnsubscribeSelected);
        if (state == "chosen, then its carrier's sender kept")
            Assert.Null(Assert.Single(confirmed.Groups, g => g.Key == promo.Key).Unsubscribe);
        Assert.Empty(transport.Targets);
        Assert.DoesNotContain("Unsubscribe: 1 of 1 succeeded", outcome.Message, StringComparison.Ordinal);
        AssertNoEndpoint(outcome.Result.Summaries);
    }

    [PostgresFact]
    public async Task ACancelledRequestStaysUnknownAndIsNeverReplayed()
    {
        // Arrange
        using var cancel = new CancellationTokenSource();
        var transport = new Transport(async ct =>
        {
            await cancel.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
        });
        await using var test = await CreateAsync(transport);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plan = await PreviewAsync(test, alias);
        var selected = Assert.IsType<CleanupPlanView>(await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, Promo(plan).Key, true, default));
        var queued = await test.Orchestrator.QueueAsync(Apply(alias, selected, selected.Digest));
        var job = await test.ClaimAsync(Guid.Parse(queued.Id));

        // Act
        var cancelled = await Record.ExceptionAsync(() => test.ExecuteAsync(job, cancel.Token));
        var sentBeforeReplay = transport.Targets.Count;
        // Running the same job again sends nothing: the plan was already applied.
        var replayed = await Record.ExceptionAsync(() => test.ExecuteAsync(job));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(cancelled);
        Assert.Equal(1, sentBeforeReplay);
        Assert.NotNull(replayed);
        Assert.Single(transport.Targets);
        Assert.DoesNotContain(test.Provider.AttemptedWrites, write => write.MessageId == "p1");
        var stopped = Assert.IsType<CleanupPlanView>(await Plans(test).GetAsync(plan.Id, default));
        Assert.Equal(CleanupUnsubscribeOutcome.Attempting, Promo(stopped).Unsubscribe!.Outcome);
        // The receipt was saved after cancellation, so Activity shows the request as unknown without its address.
        var progress = Assert.IsType<WorkItemProgress>(await test.Orchestrator.GetByIdAsync(queued.Id));
        AssertNoEndpoint(progress.Summaries);
        Assert.Contains(progress.Summaries, s => s.Value.EndsWith("One-click unsubscribe (news.example.test): unknown", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task AReconnectDuringTheReceiptCheckpointPreventsTheUnsubscribeRequest()
    {
        // Arrange
        var transport = new Transport();
        await using var test = await CreateAsync(transport);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plan = await PreviewAsync(test, alias);
        var selected = Assert.IsType<CleanupPlanView>(await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, Promo(plan).Key, true, default));
        var queued = await test.Orchestrator.QueueAsync(Apply(alias, selected, selected.Digest));
        var job = await test.ClaimAsync(Guid.Parse(queued.Id));
        string? reconnected = null;
        test.Faults.ArmBefore(command => command.Contains("UPDATE jobs.jobs SET \"Checkpoint\"", StringComparison.Ordinal),
            async () => reconnected = await ReconnectAsync(test, ConnectedAccountProviders.Google, alias, "alice"));

        // Act
        var outcome = await test.ExecuteAsync(job);

        // Assert
        Assert.Equal("reconnected", reconnected);
        Assert.Empty(transport.Targets);
        Assert.DoesNotContain(test.Provider.AttemptedWrites, write => write.MessageId == "p1");
        Assert.Contains("account changed", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CleanupUnsubscribeOutcome.Skipped,
            Promo((await Plans(test).GetAsync(plan.Id, default))!).Unsubscribe!.Outcome);
    }

    private static CleanupGroupView Promo(CleanupPlanView plan) =>
        Assert.Single(plan.Groups, g => g.DestinationId == GmailCleanupDestination.Trash);

    private static void AssertNoEndpoint(IEnumerable<TabSummary> summaries)
    {
        var json = JsonSerializer.Serialize(summaries);
        Assert.DoesNotContain("lists.example.test", json);
        Assert.DoesNotContain("encoded", json);
        Assert.DoesNotContain("https://", json);
    }

    /// <summary>A mailbox test whose promotion <c>p1</c> has synthetic raw mail, DKIM keys from fake DNS and a fake sender transport.</summary>
    private async Task<InboxDatabaseTest> CreateAsync(Transport transport, TimeProvider? clock = null)
    {
        var test = await InboxDatabaseTest.CreateAsync(postgres, services =>
        {
            if (clock is not null) services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IDkimKeyRecords>(new SyntheticDkim.KeyRecords());
            services.PostConfigure<HttpClientFactoryOptions>(IOneClickUnsubscribeSender.HttpClientName,
                options => options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = transport));
        });
        var raw = new Raw(SyntheticDkim.Signed());
        test.Provider.RawMessages = _ => raw;
        return test;
    }

    /// <summary>Serves the synthetic raw message for the promotion only.</summary>
    private sealed class Raw(byte[] promo) : IRawMessageFeature
    {
        public async Task<RawMessage> ReadAsync(string messageId, int maxBytes, ProviderRequestCheck authorize, CancellationToken ct)
        {
            await authorize(ct);
            return messageId == "p1" || messageId.EndsWith(":p1", StringComparison.Ordinal) ? RawMessage.Read(promo) : RawMessage.NotFound;
        }
    }

    private sealed class Transport(Func<CancellationToken, Task>? onSend = null) : HttpMessageHandler
    {
        public ConcurrentQueue<Uri> Targets { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Targets.Enqueue(request.RequestUri!);
            if (onSend is not null) await onSend(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
