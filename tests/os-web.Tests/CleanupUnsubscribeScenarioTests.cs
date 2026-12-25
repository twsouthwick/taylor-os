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
        var transport = new Transport();
        await using var test = await CreateAsync(transport);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);

        var plan = await PreviewAsync(test, alias);
        var promo = Promo(plan);
        Assert.Equal(new CleanupUnsubscribeView(OneClickUnsubscribeStatus.Available, SyntheticDkim.Domain, false, null), promo.Unsubscribe);
        Assert.All(plan.Groups.Where(g => g != promo), g => Assert.Null(g.Unsubscribe));
        Assert.Equal(0, plan.UnsubscribeSelected);

        // Choosing it changes the digest, so the earlier confirmation no longer applies; an unavailable group can't be chosen.
        Assert.Null(await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, plan.Groups.First(g => g != promo).Key, true, default));
        var selected = Assert.IsType<CleanupPlanView>(await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default));
        Assert.NotEqual(plan.Digest, selected.Digest);
        Assert.Equal(1, selected.UnsubscribeSelected);
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(Apply(alias, plan, plan.Digest)));
        Assert.Empty(transport.Targets);

        var outcome = await RunApplyAsync(test, alias, selected, selected.Digest);

        Assert.Equal(new Uri(SyntheticDkim.Endpoint), Assert.Single(transport.Targets));
        Assert.Contains("Unsubscribe: 1 of 1 succeeded", outcome.Message);
        Assert.Contains(("p1", GmailCleanupDestination.Trash), test.Provider.AttemptedWrites.Select(w => (w.MessageId, w.Destination)));
        var applied = Assert.IsType<CleanupPlanView>(await Plans(test).GetAsync(plan.Id, default));
        Assert.Equal(CleanupUnsubscribeOutcome.Succeeded, Promo(applied).Unsubscribe!.Outcome);
        AssertNoEndpoint(outcome.Result.Summaries);
        Assert.Contains(outcome.Result.Summaries, s => s.Value.Contains($"One-click unsubscribe ({SyntheticDkim.Domain}): succeeded", StringComparison.Ordinal));

        // Confirming again returns the finished job, so nothing is sent twice.
        var replay = await test.Orchestrator.QueueAsync(Apply(alias, selected, selected.Digest));
        Assert.Equal(WorkItemStatus.Completed, replay.Status);
        Assert.Single(transport.Targets);
    }

    [PostgresFact]
    public async Task NoRequestIsSentUnlessTheOwnerChoosesItOrWhenTheGroupIsSkipped()
    {
        var transport = new Transport();
        await using var test = await CreateAsync(transport);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plan = await PreviewAsync(test, alias);
        var promo = Promo(plan);

        // Another owner can't choose it.
        Assert.Null(await test.Bob.GetRequiredService<ITayOsUser>().Mail.CleanupPlans.SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default));

        // Skipping the group clears the choice, and it can't be chosen again while skipped.
        await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default);
        var excluded = Assert.IsType<CleanupPlanView>(await Plans(test).ExcludeGroupAsync(plan.Id, promo.Key, false, default));
        Assert.Equal(0, excluded.UnsubscribeSelected);
        Assert.Null(await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default));

        await RunApplyAsync(test, alias, excluded, excluded.Digest);
        Assert.Empty(transport.Targets);

        // Not choosing it sends nothing either.
        var next = await PreviewAsync(test, alias);
        Assert.Equal(OneClickUnsubscribeStatus.Available, Assert.Single(next.Groups, g => g.Unsubscribe is not null).Unsubscribe!.Status);
        await RunApplyAsync(test, alias, next, next.Digest);
        Assert.Empty(transport.Targets);
    }

    [PostgresFact]
    public async Task AnUnsignedMessageIsNotOfferedAndCannotBeChosen()
    {
        var transport = new Transport();
        await using var test = await CreateAsync(transport, unsigned: true);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);

        var plan = await PreviewAsync(test, alias);
        var promo = Promo(plan);
        Assert.NotEqual(OneClickUnsubscribeStatus.Available, promo.Unsubscribe!.Status);
        Assert.Null(promo.Unsubscribe.Domain);
        Assert.Null(await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default));

        await RunApplyAsync(test, alias, plan, plan.Digest);
        Assert.Empty(transport.Targets);
    }

    [PostgresFact]
    public async Task AConfirmedPreviewThatExpiresBeforeTheRequestSendsNothing()
    {
        var transport = new Transport();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var test = await CreateAsync(transport, clock);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plan = await PreviewAsync(test, alias);
        var selected = Assert.IsType<CleanupPlanView>(await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, Promo(plan).Key, true, default));
        var job = await test.Orchestrator.QueueAsync(Apply(alias, selected, selected.Digest));

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Null(await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, Promo(plan).Key, false, default));
        var outcome = await test.RunAsync(Guid.Parse(job.Id));

        Assert.Empty(transport.Targets);
        Assert.Equal(CleanupUnsubscribeOutcome.Skipped, Promo((await Plans(test).GetAsync(plan.Id, default))!).Unsubscribe!.Outcome);
        Assert.Contains("Unsubscribe: 0 of 1 succeeded", outcome.Message);
    }

    [PostgresFact]
    public async Task ACancelledRequestStaysUnknownAndIsNeverReplayed()
    {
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

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => test.ExecuteAsync(job, cancel.Token));

        Assert.Single(transport.Targets);
        Assert.DoesNotContain(test.Provider.AttemptedWrites, write => write.MessageId == "p1");
        var stopped = Assert.IsType<CleanupPlanView>(await Plans(test).GetAsync(plan.Id, default));
        Assert.Equal(CleanupUnsubscribeOutcome.Attempting, Promo(stopped).Unsubscribe!.Outcome);
        // The receipt was saved after cancellation, so Activity shows the request as unknown without its address.
        var progress = Assert.IsType<WorkItemProgress>(await test.Orchestrator.GetByIdAsync(queued.Id));
        AssertNoEndpoint(progress.Summaries);
        Assert.Contains(progress.Summaries, s => s.Value.EndsWith("One-click unsubscribe (news.example.test): unknown", StringComparison.Ordinal));

        // Running the same job again sends nothing: the plan was already applied.
        await Assert.ThrowsAnyAsync<Exception>(() => test.ExecuteAsync(job));
        Assert.Single(transport.Targets);
    }

    [PostgresFact]
    public async Task AReconnectDuringTheReceiptCheckpointPreventsTheUnsubscribeRequest()
    {
        var transport = new Transport();
        await using var test = await CreateAsync(transport);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plan = await PreviewAsync(test, alias);
        var selected = Assert.IsType<CleanupPlanView>(await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, Promo(plan).Key, true, default));
        var queued = await test.Orchestrator.QueueAsync(Apply(alias, selected, selected.Digest));
        var job = await test.ClaimAsync(Guid.Parse(queued.Id));
        var reconnected = false;
        test.Faults.ArmBefore(command => command.Contains("UPDATE jobs.jobs SET \"Checkpoint\"", StringComparison.Ordinal),
            async () =>
            {
            Assert.Equal("reconnected", await ReconnectAsync(test, ConnectedAccountProviders.Google, alias, "alice"));
                reconnected = true;
            });

        var outcome = await test.ExecuteAsync(job);

        Assert.True(reconnected);
        Assert.Empty(transport.Targets);
        Assert.DoesNotContain(test.Provider.AttemptedWrites, write => write.MessageId == "p1");
        Assert.Contains("account changed", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CleanupUnsubscribeOutcome.Skipped,
            Promo((await Plans(test).GetAsync(plan.Id, default))!).Unsubscribe!.Outcome);
    }

    [PostgresFact]
    public async Task ExcludingAnUnsubscribeCarrierHidesItsChoiceFromTheRemainingMixedGroup()
    {
        var transport = new Transport();
        await using var test = await CreateAsync(transport);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plan = await PreviewAsync(test, alias);
        var promo = Promo(plan);
        var selected = Assert.IsType<CleanupPlanView>(await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default));

        await using (var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(test.OwnerId))
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE mail.cleanup_plan_items SET \"GroupKey\" = {promo.Key} WHERE \"PlanId\" = {plan.Id} AND \"ProviderMessageId\" = 'n1'");
        }

        Assert.True(await Plans(test).KeepSenderAsync(alias, "p1", default));
        var updated = Assert.IsType<CleanupPlanView>(await Plans(test).GetAsync(plan.Id, default));
        var mixed = Assert.Single(updated.Groups, group => group.Key == promo.Key);
        Assert.False(mixed.Excluded);
        Assert.Null(mixed.Unsubscribe);
        Assert.Null(await Plans(test).SetUnsubscribeSelectedAsync(alias, plan.Id, promo.Key, true, default));

        await RunApplyAsync(test, alias, updated, updated.Digest);
        Assert.Empty(transport.Targets);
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
    private async Task<InboxDatabaseTest> CreateAsync(Transport transport, TimeProvider? clock = null, bool unsigned = false)
    {
        var test = await InboxDatabaseTest.CreateAsync(postgres, services =>
        {
            if (clock is not null) services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IDkimKeyRecords>(new SyntheticDkim.KeyRecords());
            services.PostConfigure<HttpClientFactoryOptions>(IOneClickUnsubscribeSender.HttpClientName,
                options => options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = transport));
        });
        var raw = new Raw(unsigned ? SyntheticDkim.Serialize(SyntheticDkim.Message()) : SyntheticDkim.Signed());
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
