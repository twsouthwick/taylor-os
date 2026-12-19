using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.Infrastructure.InboxDataTest;

namespace TayOs.Tests;

/// <summary>
/// Cleanup previews, confirmation and apply bookkeeping against PostgreSQL. No provider is called: these tests cover
/// what may be moved, never the move itself.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class CleanupPlanStoreTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task BriefingRetainsCorrectionsOutsideTheWindowAndHandledMailDoesNotTakeASlot()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var data = test.Data;
        var alias = await test.ConnectAsync("google", cleanup: true);
        var handled = Message("a", "Review budget");
        var kept = Message("b", "Delivery update");
        var newcomer = Message("c", "New request");
        await data.SeedAsync(data.OwnerId, alias, handled, kept);
        await data.ClassifyAsync(data.OwnerId, alias, ("a", MailCategory.Reply, MailSuggestion.Keep),
            ("b", MailCategory.None, MailSuggestion.Archive));

        var first = await SaveBriefingAsync(2);
        var revision = Assert.Single(first.Messages, m => m.Id == "a").ContentVersion;
        var undo = Assert.IsType<InboxAttentionUndo>(await data.Inbox.DismissAsync(data.OwnerId, alias, "a", revision,
            InboxDisposition.NotForMe, default));
        var dismissed = Assert.Single((await data.Briefings.ReadAsync(data.OwnerId, alias, default))!.Messages, m => m.Id == "a");
        Assert.Equal(BriefingSection.Fyi, dismissed.Section);
        Assert.False(dismissed.CanMove);
        Assert.True(await data.Inbox.UndoDismissalAsync(data.OwnerId, undo, default));
        Assert.Equal(BriefingSection.NeedsYou, Assert.Single((await data.Briefings.ReadAsync(data.OwnerId, alias, default))!.Messages,
            m => m.Id == "a").Section);
        Assert.True(await data.Briefings.UpdateAsync(data.OwnerId, alias, first.Revision, current =>
            current with { Messages = current.Messages.Select(m => m.Id == "a"
                ? m with { Section = BriefingSection.Handled } : m with { Keep = true }).ToArray() }, default));
        Assert.Empty((await data.Inbox.GetTodayAsync(data.OwnerId, default)).NeedsYou.Messages);

        await data.SeedAsync(data.OwnerId, alias, handled, kept, newcomer);
        await data.ClassifyAsync(data.OwnerId, alias, ("c", MailCategory.Reply, MailSuggestion.Keep));
        var second = await SaveBriefingAsync(1);
        Assert.Equal("c", Assert.Single(second.Messages).Id);
        Assert.True(second.Corrections["b"].Keep);

        await data.SeedAsync(data.OwnerId, alias, handled, kept);
        var next = Assert.IsType<BriefingSnapshot>(await data.Briefings.ReadInputsAsync(data.OwnerId, alias, 1, default));
        Assert.Equal("b", Assert.Single(next.Messages).Id);
        Assert.True(next.Corrections["b"].Keep);
        Assert.Equal(BriefingSection.Handled, next.Corrections["a"].Section);

        await data.SeedAsync(data.OwnerId, alias, handled, kept with { Preview = "Delivery update changed." });
        var changed = Assert.IsType<BriefingSnapshot>(await data.Briefings.ReadInputsAsync(data.OwnerId, alias, 1, default));
        Assert.DoesNotContain("b", changed.Corrections.Keys);
        Assert.True(await data.Briefings.UpdateAsync(data.OwnerId, alias, second.Revision, current =>
            current with { Messages = current.Messages.Select(m => m with { Section = BriefingSection.Fyi, Keep = true }).ToArray() }, default));
        Assert.Empty((await data.Inbox.GetTodayAsync(data.OwnerId, default)).NeedsYou.Messages);

        async Task<InboxBriefing> SaveBriefingAsync(int limit)
        {
            var queue = data.Queue;
            var queued = await queue.EnqueueAsync(data.OwnerId, new(Guid.NewGuid().ToString("N"), "mail", "Refresh",
                Kind: JobKind.DigestInboxBriefing, ConnectionAlias: alias), true, default);
            var running = Assert.IsType<JobSnapshot>(await data.SystemJobs.ClaimAsync(default));
            Assert.Equal(queued.Id, running.Id);
            var snapshot = Assert.IsType<BriefingSnapshot>(await data.Briefings.ReadInputsAsync(data.OwnerId, alias, limit, default));
            var briefing = new InboxBriefing(running.Id, Guid.NewGuid(), snapshot.GrantRevision, test.Clock.GetUtcNow(),
                snapshot.Messages.Select(m => new BriefingMessage(m.Id, m.ContentVersion, m.Sender, m.Subject, m.Section, m.Section,
                    m.Subject, "", [], m.CanCleanUp)).ToArray(), [], 0)
            {
                Corrections = snapshot.Corrections,
                UsesSavedDispositions = true
            };
            Assert.True(await queue.FinishAsync(running, WorkItemStatus.Completed, "Done.", null,
                new JobResult([], [], 1, 0) { InboxBriefing = briefing }, TimeSpan.Zero, default));
            return briefing;
        }
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyBriefingCorrectionsAreReconciledBeforeInboxReadsOrCleanup(bool cleanupFirst)
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var data = test.Data;
        var alias = await test.ConnectAsync("google", cleanup: true);
        var owner = data.OwnerId;
        var inbox = data.Inbox;
        var briefings = data.Briefings;
        var queue = data.Queue;
        var handled = Message("handled", "Old request");
        var dismissed = Message("dismissed", "Someone else's request");
        var promoted = Message("promoted", "Please review");
        var stale = Message("stale", "Previous request");
        await data.SeedAsync(owner, alias, handled, dismissed, promoted, stale);
        await data.ClassifyAsync(owner, alias, ("handled", MailCategory.Reply, MailSuggestion.Archive),
            ("dismissed", MailCategory.Reply, MailSuggestion.Archive), ("promoted", MailCategory.None, MailSuggestion.Archive),
            ("stale", MailCategory.Reply, MailSuggestion.Archive));
        var input = Assert.IsType<BriefingSnapshot>(await briefings.ReadInputsAsync(owner, alias, 10, default));
        var sections = new Dictionary<string, BriefingSection>
        {
            ["handled"] = BriefingSection.Handled,
            ["dismissed"] = BriefingSection.Fyi,
            ["promoted"] = BriefingSection.NeedsYou,
            ["stale"] = BriefingSection.Handled
        };
        var queued = await queue.EnqueueAsync(owner, new("legacy", "mail", "Refresh",
            Kind: JobKind.DigestInboxBriefing, ConnectionAlias: alias), true, default);
        var job = Assert.IsType<JobSnapshot>(await data.SystemJobs.ClaimAsync(default));
        Assert.Equal(queued.Id, job.Id);
        var legacy = new InboxBriefing(job.Id, Guid.NewGuid(), input.GrantRevision, test.Clock.GetUtcNow(),
            input.Messages.Where(m => m.Id != "promoted").Select(m => new BriefingMessage(m.Id, m.ContentVersion, m.Sender,
                m.Subject, m.Section, sections[m.Id], m.Subject, "", [], m.CanCleanUp, m.Id == "dismissed")).ToArray(), [], 0)
        {
            Corrections = input.Messages.ToDictionary(m => m.Id,
                m => new BriefingCorrection(m.ContentVersion, sections[m.Id], m.Id == "dismissed", []))
        };
        Assert.True(await queue.FinishAsync(job, WorkItemStatus.Completed, "Done.", null,
            new JobResult([], [], 1, 0) { InboxBriefing = legacy }, TimeSpan.Zero, default));
        await data.SeedAsync(owner, alias, handled, dismissed, promoted, stale with { Preview = "Different content." });
        await data.ClassifyAsync(owner, alias, ("stale", MailCategory.None, MailSuggestion.Archive));

        if (cleanupFirst)
        {
            var preview = await queue.EnqueueAsync(owner, new("preview", "mail", "Review",
                Kind: JobKind.BuildCleanupPreview, ConnectionAlias: alias), true, default);
            var running = Assert.IsType<JobSnapshot>(await data.SystemJobs.ClaimAsync(default));
            Assert.Equal(preview.Id, running.Id);
            var (result, plan) = await data.BriefingCleanup.BuildAsync(owner, alias, running.Id, input.GrantRevision,
                new(owner, running.Id, running.LeaseToken), default);
            Assert.Equal(CleanupBuildResult.Saved, result);
            Assert.Equal(["stale"], await test.IncludedAsync(Assert.IsType<CleanupPlanView>(plan)));
        }

        var today = await inbox.GetTodayAsync(owner, default);
        Assert.Equal("promoted", Assert.Single(today.NeedsYou.Messages).MessageId);
        var briefing = Assert.IsType<InboxBriefing>(await briefings.ReadAsync(owner, alias, default));
        var kept = Assert.Single(briefing.Messages);
        Assert.Equal(("dismissed", BriefingSection.Fyi, true), (kept.Id, kept.Section, kept.KeepLocked));
        Assert.True(await inbox.SetHandledAsync(owner, alias, "handled", false, default));
        Assert.Contains((await inbox.GetTodayAsync(owner, default)).NeedsYou.Messages, m => m.MessageId == "handled");
    }

    [PostgresFact]
    public async Task BriefingCleanupBindsAccountRevisionAndNeverIncludesNeedsYou()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var data = test.Data;
        var alias = await test.ConnectAsync("google", cleanup: true);
        var otherAlias = await test.ConnectAsync("graph", cleanup: true);
        await test.SeedStandardInboxAsync(alias);
        await data.SeedAsync(data.OwnerId, otherAlias, Message("elsewhere", "Different connection"));
        var queue = data.Queue;
        var store = data.Briefings;
        var plans = data.BriefingCleanup;
        var snapshot = Assert.IsType<BriefingSnapshot>(await store.ReadInputsAsync(data.OwnerId, alias, 40, default));
        Assert.Equal(BriefingSection.NeedsYou, snapshot.Messages[0].Section);
        Assert.DoesNotContain(snapshot.Messages, m => m.Id is "elsewhere" or "h1");

        var digestJob = await QueueAndClaimAsync(new("brief", "mail", "Briefing", Kind: JobKind.DigestInboxBriefing, ConnectionAlias: alias));
        var briefing = new InboxBriefing(digestJob.Id, Guid.NewGuid(), snapshot.GrantRevision, test.Clock.GetUtcNow(),
            snapshot.Messages.Select(m => new BriefingMessage(m.Id, m.ContentVersion, m.Sender, m.Subject, m.Section, m.Section,
                m.Subject, "", [], m.CanCleanUp)).ToArray(), [], 0);
        var result = new JobResult([], [], 1, 0) { InboxBriefing = briefing };
        Assert.True(await queue.FinishAsync(digestJob, WorkItemStatus.Completed, "Done.", null, result, TimeSpan.Zero, default));
        Assert.Null(await store.ReadAsync(data.OtherOwnerId, alias, default));
        Assert.Null(await store.ReadAsync(data.OwnerId, otherAlias, default));

        var prepare = new TabWorkRequest("preview", "mail", "Prepare", Kind: JobKind.PrepareBriefingCleanup, ConnectionAlias: alias)
        {
            BriefingCleanup = new(briefing.JobId, briefing.Revision, BriefingCleanupScope.All, false)
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            queue.EnqueueAsync(data.OwnerId, prepare with { ConnectionAlias = otherAlias }, true, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(data.OtherOwnerId, prepare, true, default));
        var previewJob = await QueueAndClaimAsync(prepare);
        var (status, plan, dropped) = await plans.SaveBriefingAsync(data.OwnerId, alias, previewJob.Id, snapshot.GrantRevision,
            Lease(previewJob), prepare.BriefingCleanup!, default);
        Assert.Equal(CleanupBuildResult.Saved, status);
        Assert.Equal(0, dropped);
        Assert.Equal(["n1", "n2", "p1"], await test.IncludedAsync(plan!));
        Assert.True(await queue.FinishAsync(previewJob, WorkItemStatus.Completed, "Ready.", null, null, TimeSpan.Zero, default));

        var excluded = Assert.IsType<CleanupPlanView>(await plans.SetBriefingGroupSelectedAsync(data.OwnerId, alias,
            previewJob.Id, plan!.Groups.Single(g => g.DestinationId == CleanupGrouping.GmailTrash).Key, false, default));
        var confirm = new TabWorkRequest("apply", "mail", "Apply", Kind: JobKind.ApplyCleanupPlan, ConnectionAlias: alias,
            PreviewJobId: previewJob.Id, ConfirmationDigest: excluded.Digest);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            queue.EnqueueAsync(data.OwnerId, confirm with { ConfirmationDigest = plan.Digest }, false, default));
        var applyJob = await QueueAndClaimAsync(confirm);

        Assert.True(await store.UpdateAsync(data.OwnerId, alias, briefing.Revision, current =>
            current with { Messages = current.Messages.Select(m => m.Id == "n1" ? m with { Section = BriefingSection.NeedsYou } : m).ToArray() }, default));
        await data.ClassifyAsync(data.OwnerId, alias, ("n1", MailCategory.None, MailSuggestion.Delete));
        Assert.Contains((await data.Inbox.GetTodayAsync(data.OwnerId, default)).NeedsYou.Messages, m => m.MessageId == "n1");
        var refreshed = Assert.IsType<BriefingSnapshot>(await store.ReadInputsAsync(data.OwnerId, alias, 40, default));
        var promoted = Assert.Single(refreshed.Messages, m => m.Id == "n1");
        Assert.Equal(BriefingSection.NeedsYou, promoted.Section);
        Assert.False(promoted.CanCleanUp);
        var started = await plans.BeginApplyAsync(data.OwnerId, applyJob.Id, Lease(applyJob), default);
        Assert.Equal(CleanupStartResult.Started, started.Result);
        Assert.Equal(2, started.Skipped);
        Assert.Empty(started.Items!);
        await plans.FinishApplyAsync(data.OwnerId, started.PlanId, "No eligible items.", default);
        Assert.True(await queue.FinishAsync(applyJob, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));

        Assert.Equal(InboxWriteResult.Saved, (await data.ApplyAsync(data.OwnerId, alias,
            new([Message("n1", "New content")], [], false, "changed", false))).Result);
        await data.ClassifyAsync(data.OwnerId, alias, ("n1", MailCategory.None, MailSuggestion.Archive));
        Assert.DoesNotContain((await data.Inbox.GetTodayAsync(data.OwnerId, default)).NeedsYou.Messages, m => m.MessageId == "n1");

        async Task<JobSnapshot> QueueAndClaimAsync(TabWorkRequest request)
        {
            var queued = await queue.EnqueueAsync(data.OwnerId, request, request.Kind != JobKind.ApplyCleanupPlan, default);
            var running = Assert.IsType<JobSnapshot>(await data.SystemJobs.ClaimAsync(default));
            Assert.Equal(queued.Id, running.Id);
            return running;
        }

        JobLease Lease(JobSnapshot job) => new(data.OwnerId, job.Id, job.LeaseToken);
    }

    [PostgresFact]
    public async Task APreviewGroupsSuggestedCleanupAndNeverIncludesNeedsYouHandledOrKeptMail()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias);

        var plan = await test.BuildAsync(alias);

        Assert.Equal(CleanupPlanStatus.Prepared, plan.Status);
        Assert.Collection(plan.Groups, news =>
        {
            Assert.Equal((2, CleanupGrouping.GmailArchive, false), (news.Count, news.DestinationId, news.Excluded));
            Assert.Equal("News <news@example.test>", news.Sender);
        }, promo => Assert.Equal((1, CleanupGrouping.GmailTrash), (promo.Count, promo.DestinationId)));
        Assert.Equal(plan.ExpiresAtUtc, plan.CreatedAtUtc + CleanupPlanStore.PreviewLifetime);
        await using var db = await test.Data.Scoped.CreateDbContextAsync(test.Data.OwnerId);
        Assert.Equal(["n1", "n2", "p1"], await db.CleanupPlanItems.Select(i => i.ProviderMessageId).OrderBy(id => id).ToListAsync());
    }

    [PostgresFact]
    public async Task CleanupNeedsTheExplicitScopeUpgrade()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("graph", cleanup: false);
        await test.SeedStandardInboxAsync(alias);

        var (result, plan) = await test.TryBuildAsync(alias);

        Assert.Equal((CleanupBuildResult.CleanupNotEnabled, null), (result, plan));
    }

    [PostgresFact]
    public async Task OnlyTheOwnersExactUnexpiredPreviewCanBeConfirmedAndOnlyOnce()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias);
        var plan = await test.BuildAsync(alias);

        await Assert.ThrowsAsync<InvalidOperationException>(() => test.ConfirmAsync(plan.Id, "not-the-digest"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.ConfirmAsync(plan.Id, plan.Digest, test.Data.OtherOwnerId));

        // Skipping a group changes what would move, so the earlier digest no longer confirms it.
        var promo = plan.Groups.Single(g => g.DestinationId == CleanupGrouping.GmailTrash);
        var changed = Assert.IsType<CleanupPlanView>(await test.Store.ExcludeGroupAsync(test.Data.OwnerId, plan.Id, promo.Key, false, default));
        Assert.NotEqual(plan.Digest, changed.Digest);
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.ConfirmAsync(plan.Id, plan.Digest));

        var jobs = await Task.WhenAll(test.ConfirmAsync(plan.Id, changed.Digest), test.ConfirmAsync(plan.Id, changed.Digest));
        Assert.Equal(jobs[0].Id, jobs[1].Id);
        Assert.Equal((JobKind.ApplyCleanupPlan, alias, false), (jobs[0].Kind, jobs[0].ConnectionAlias, jobs[0].ReplaySafe));
        var confirmed = Assert.IsType<CleanupPlanView>(await test.Store.GetLatestAsync(test.Data.OwnerId, alias, default));
        Assert.Equal(CleanupPlanStatus.Confirmed, confirmed.Status);
        Assert.Null(await test.Store.ExcludeGroupAsync(test.Data.OwnerId, plan.Id, confirmed.Groups[0].Key, false, default));

        // Confirming again after the apply ran returns that finished job; it never queues a second apply.
        await test.FinishAsync(jobs[0], WorkItemStatus.Completed);
        var replay = await test.ConfirmAsync(plan.Id, changed.Digest);
        Assert.Equal((jobs[0].Id, WorkItemStatus.Completed), (replay.Id, replay.Status));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.ConfirmAsync(plan.Id, plan.Digest));
        Assert.Null(await test.Data.SystemJobs.ClaimAsync(default));

        // That job ended without applying, so the plan is finalized rather than shown as still running.
        var orphaned = Assert.IsType<CleanupPlanView>(await test.Store.GetLatestAsync(test.Data.OwnerId, alias, default));
        Assert.Equal(CleanupPlanStatus.Applied, orphaned.Status);
        Assert.All(orphaned.Groups.Where(g => !g.Excluded), g => Assert.Equal((0, g.Count), (g.Moved, g.Skipped)));
    }

    [PostgresFact]
    public async Task AnExpiredOrSupersededPreviewCannotBeConfirmed()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias);
        var first = await test.BuildAsync(alias);
        var second = await test.BuildAsync(alias);

        await Assert.ThrowsAsync<InvalidOperationException>(() => test.ConfirmAsync(first.Id, first.Digest));

        test.Clock.Advance(CleanupPlanStore.PreviewLifetime);
        Assert.Equal(CleanupPlanStatus.Expired, (await test.Store.GetLatestAsync(test.Data.OwnerId, alias, default))!.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.ConfirmAsync(second.Id, second.Digest));
    }

    [PostgresFact]
    public async Task ReconnectingExpiresTheConfirmedPlanBeforeAnythingMoves()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias);
        var plan = await test.BuildAsync(alias);
        var apply = await test.ConfirmAsync(plan.Id, plan.Digest);

        await test.Data.ReconnectAsync(test.Data.OwnerId, alias, "google", "alice-google");

        Assert.Equal(CleanupPlanStatus.Expired, (await test.Store.GetLatestAsync(test.Data.OwnerId, alias, default))!.Status);
        Assert.Null(await test.Data.SystemJobs.ClaimAsync(default));
        await using var db = await test.Data.Scoped.CreateDbContextAsync(test.Data.OwnerId);
        Assert.False(await db.Jobs.AnyAsync(j => j.Id == apply.Id));
        Assert.False((await test.Data.Accounts.GetGrantAsync(test.Data.OwnerId, alias, default))!.CleanupEnabled);
    }

    [PostgresFact]
    public async Task ApplyRevalidatesEveryItemRecordsPartialResultsAndRunsOnce()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias);
        var plan = await test.BuildAsync(alias);
        await test.ConfirmAsync(plan.Id, plan.Digest);
        // After confirmation n2 starts needing the owner, so it must not move.
        await test.Data.ClassifyAsync(test.Data.OwnerId, alias, ("n2", MailCategory.Reply, MailSuggestion.Archive));

        var (job, lease) = await test.ClaimAsync(JobKind.ApplyCleanupPlan);
        var start = await test.Store.BeginApplyAsync(test.Data.OwnerId, job.Id, lease, default);
        Assert.Equal((CleanupStartResult.Started, plan.Id, 1), (start.Result, start.PlanId, start.Skipped));
        Assert.Equal(["n1", "p1"], start.Items!.Select(i => i.MessageId).Order());

        Assert.Equal(CleanupStartResult.Started, await test.Store.MarkAttemptingAsync(test.Data.OwnerId, plan.Id, "n1", lease, default));
        await test.Store.RecordOutcomeAsync(test.Data.OwnerId, plan.Id, "n1", CleanupItemOutcome.Moved, null, default);
        Assert.Equal(CleanupStartResult.Started, await test.Store.MarkAttemptingAsync(test.Data.OwnerId, plan.Id, "p1", lease, default));
        Assert.Equal(CleanupStartResult.NotConfirmed, await test.Store.MarkAttemptingAsync(test.Data.OwnerId, plan.Id, "p1", lease, default));
        var finished = Assert.IsType<CleanupPlanView>(await test.Store.FinishApplyAsync(test.Data.OwnerId, plan.Id, "Stopped.", default));

        Assert.Equal(CleanupPlanStatus.Applied, finished.Status);
        var news = finished.Groups.Single(g => g.DestinationId == CleanupGrouping.GmailArchive);
        Assert.Equal((1, 1, 0, 0), (news.Moved, news.Skipped, news.Failed, news.Unknown));
        // p1 was attempted but its outcome never arrived, so it reads as unknown rather than moved.
        var promo = finished.Groups.Single(g => g.DestinationId == CleanupGrouping.GmailTrash);
        Assert.Equal((0, 0, 0, 1), (promo.Moved, promo.Skipped, promo.Failed, promo.Unknown));
        var remaining = (await test.Data.Inbox.GetOverviewAsync(test.Data.OwnerId, default)).Messages.Select(m => m.MessageId);
        Assert.DoesNotContain("n1", remaining);
        Assert.Contains("p1", remaining);
        Assert.Equal(1, (await test.Store.ListPreferencesAsync(test.Data.OwnerId, alias, default))
            .Single(p => p.SenderKey == "news@example.test").Approved);

        Assert.Equal(CleanupStartResult.NotConfirmed, (await test.Store.BeginApplyAsync(test.Data.OwnerId, job.Id, lease, default)).Result);
    }

    [PostgresFact]
    public async Task KeepingASenderDropsAllItsGroupsAndEachWriteRechecksTheMessage()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias, (Message("n3", "Event invite") with { Sender = "News <news@example.test>" }, MailSuggestion.Delete));
        var plan = await test.BuildAsync(alias);
        Assert.Equal(2, plan.Groups.Count(g => g.Sender.Contains("news@", StringComparison.Ordinal)));

        var archive = plan.Groups.Single(g => g.DestinationId == CleanupGrouping.GmailArchive);
        var kept = Assert.IsType<CleanupPlanView>(await test.Store.ExcludeGroupAsync(test.Data.OwnerId, plan.Id, archive.Key, true, default));
        Assert.All(kept.Groups.Where(g => g.Sender.Contains("news@", StringComparison.Ordinal)), g => Assert.True(g.Excluded));
        Assert.Equal(1, kept.Included);

        await test.ConfirmAsync(plan.Id, kept.Digest);
        var (job, lease) = await test.ClaimAsync(JobKind.ApplyCleanupPlan);
        var start = await test.Store.BeginApplyAsync(test.Data.OwnerId, job.Id, lease, default);
        Assert.Equal("p1", Assert.Single(start.Items!).MessageId);

        // The owner handles p1 after the run started; its write is skipped at the last check.
        Assert.True(await test.Data.Inbox.SetHandledAsync(test.Data.OwnerId, alias, "p1", true, default));
        Assert.Equal(CleanupStartResult.Skipped, await test.Store.MarkAttemptingAsync(test.Data.OwnerId, plan.Id, "p1", lease, default));
        var finished = Assert.IsType<CleanupPlanView>(await test.Store.FinishApplyAsync(test.Data.OwnerId, plan.Id, "Stopped.", default));
        var promo = finished.Groups.Single(g => !g.Excluded);
        Assert.Equal((0, 1, 0, 0), (promo.Moved, promo.Skipped, promo.Failed, promo.Unknown));
    }

    [PostgresFact]
    public async Task AutomaticNeedsYouProtectsMailAtBothApplyChecks()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias);
        var plan = await test.BuildAsync(alias);
        await test.ConfirmAsync(plan.Id, plan.Digest);
        var (job, lease) = await test.ClaimAsync(JobKind.ApplyCleanupPlan);
        var owner = test.Data.OwnerId;
        var grant = (await test.Data.Accounts.GetGrantAsync(owner, alias, default))!.Revision;
        await using var db = await test.Data.Scoped.CreateDbContextAsync(owner);
        db.InboxTriageStates.Add(new()
        {
            OwnerId = owner, MailboxAlias = alias, GrantRevision = grant, ReportId = Guid.NewGuid(),
            Revision = Guid.NewGuid(), ReportedAtUtc = test.Clock.GetUtcNow()
        });
        await db.SaveChangesAsync();
        await MarkNeedsYouAsync("n1");

        var start = await test.Store.BeginApplyAsync(owner, job.Id, lease, default);
        Assert.Equal(CleanupStartResult.Started, start.Result);
        Assert.Equal(1, start.Skipped);
        Assert.DoesNotContain(start.Items!, i => i.MessageId == "n1");
        Assert.Contains(start.Items!, i => i.MessageId == "p1");

        await MarkNeedsYouAsync("p1");
        Assert.Equal(CleanupStartResult.Skipped, await test.Store.MarkAttemptingAsync(owner, plan.Id, "p1", lease, default));
        Assert.Equal(CleanupStartResult.Started, await test.Store.MarkAttemptingAsync(owner, plan.Id, "n2", lease, default));

        Task<int> MarkNeedsYouAsync(string id) => db.InboxMessages.Where(m => m.MailboxAlias == alias && m.ProviderMessageId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.Triage, "synthetic-result").SetProperty(m => m.TriageNeedsYouGrant, grant));
    }

    [PostgresFact]
    public async Task KeepAndLearnedRulesArePerMailboxAndCanBeForgottenOrReset()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var gmail = await test.ConnectAsync("google", cleanup: true);
        var outlook = await test.ConnectAsync("graph", cleanup: true);
        await test.SeedStandardInboxAsync(gmail);
        await test.SeedStandardInboxAsync(outlook);

        for (var declines = 0; declines < InboxSenderPreference.LearnAfterDeclines; declines++)
        {
            var plan = await test.BuildAsync(gmail);
            var news = plan.Groups.Single(g => g.Sender.Contains("news@", StringComparison.Ordinal));
            await test.Store.ExcludeGroupAsync(test.Data.OwnerId, plan.Id, news.Key, false, default);
        }

        var learned = Assert.Single(await test.Store.ListPreferencesAsync(test.Data.OwnerId, gmail, default),
            p => p.SenderKey == "news@example.test");
        Assert.Equal((false, true, InboxSenderPreference.LearnAfterDeclines), (learned.KeepAlways, learned.Learned, learned.Declined));
        Assert.DoesNotContain((await test.BuildAsync(gmail)).Groups, g => g.Sender.Contains("news@", StringComparison.Ordinal));
        Assert.Contains((await test.BuildAsync(outlook)).Groups, g => g.Sender.Contains("news@", StringComparison.Ordinal));
        var leftAlone = await test.GroupAsync(gmail, InboxGroup.LeftAlone);
        Assert.Contains(leftAlone, m => m.MessageId == "n1" && m.LeftAloneReason!.Contains("declined", StringComparison.Ordinal));
        Assert.DoesNotContain(await test.GroupAsync(outlook, InboxGroup.LeftAlone), m => m.MessageId == "n1");

        Assert.True(await test.Store.ForgetSenderAsync(test.Data.OwnerId, gmail, "news@example.test", default));
        Assert.Contains(await test.GroupAsync(gmail, InboxGroup.SuggestedCleanup), m => m.MessageId == "n1");

        Assert.True(await test.Store.KeepSenderAsync(test.Data.OwnerId, gmail, "p1", default));
        Assert.Contains(await test.GroupAsync(gmail, InboxGroup.LeftAlone), m => m.MessageId == "p1" && m.LeftAloneReason is not null);
        Assert.False(await test.Store.KeepSenderAsync(test.Data.OtherOwnerId, gmail, "n1", default));
        Assert.Equal(2, await test.Store.ResetPreferencesAsync(test.Data.OwnerId, gmail, default));
        Assert.Empty(await test.Store.ListPreferencesAsync(test.Data.OwnerId, gmail, default));
        Assert.Contains(await test.GroupAsync(gmail, InboxGroup.SuggestedCleanup), m => m.MessageId == "p1");
    }

    [PostgresFact]
    public async Task SkippingTwoGroupsInOnePreviewCountsAsOneDecline()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias, (Message("n3", "Event invite") with { Sender = "News <news@example.test>" }, MailSuggestion.Delete));
        var plan = await test.BuildAsync(alias);

        foreach (var group in plan.Groups.Where(g => g.Sender.Contains("news@", StringComparison.Ordinal)).ToList())
        {
            await test.Store.ExcludeGroupAsync(test.Data.OwnerId, plan.Id, group.Key, false, default);
        }

        var news = Assert.Single(await test.Store.ListPreferencesAsync(test.Data.OwnerId, alias, default), p => p.SenderKey == "news@example.test");
        Assert.Equal((1, false), (news.Declined, news.Learned));
    }

    [PostgresFact]
    public async Task ASemanticPreviewJoinsGroupsBySimilarMeaningAndExplainsWhy()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias, (Message("b1", "Your bulletin"), MailSuggestion.Archive));
        await test.EmbedAsync(alias, ("n1", [1, 0, 0]), ("n2", [1, 0.05f, 0]), ("b1", [0.98f, 0.1f, 0]), ("p1", [0, 1, 0]));

        // Disabled embeddings keep the exact pattern grouping.
        var exact = await test.BuildAsync(alias);
        Assert.Equal(3, exact.Groups.Count);
        Assert.All(exact.Groups, g => Assert.Equal(CleanupGrouping.MatchReason(g.Count, 0, null), g.MatchReason));

        var semantic = await test.BuildAsync(alias, Semantic);
        var news = semantic.Groups.Single(g => g.DestinationId == CleanupGrouping.GmailArchive);
        Assert.Equal((3, "News <news@example.test>"), (news.Count, news.Sender));
        Assert.Contains("1 more is similar in meaning", news.MatchReason, StringComparison.Ordinal);
        Assert.Equal(2, semantic.Groups.Count);
        await using var db = await test.Data.Scoped.CreateDbContextAsync(test.Data.OwnerId);
        var b1 = await db.CleanupPlanItems.SingleAsync(i => i.PlanId == semantic.Id && i.ProviderMessageId == "b1");
        Assert.InRange(b1.Similarity!.Value, Semantic.Threshold, 1);
        Assert.Equal(semantic.Digest, CleanupGrouping.Digest(semantic.Id,
            (await test.Data.Accounts.GetGrantAsync(test.Data.OwnerId, alias, default))!.Revision,
            await db.CleanupPlanItems.Where(i => i.PlanId == semantic.Id).ToListAsync()));
    }

    [PostgresFact]
    public async Task LearnedKeepsProtectCloseNeighboursUntilTheSenderIsForgotten()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        var other = await test.ConnectAsync("graph", cleanup: true);
        await test.SeedStandardInboxAsync(alias, (Message("b1", "Your bulletin"), MailSuggestion.Archive));
        await test.SeedStandardInboxAsync(other, (Message("b1", "Your bulletin"), MailSuggestion.Archive));
        await test.EmbedAsync(alias, ("n1", [1, 0, 0]), ("n2", [1, 0.05f, 0]), ("b1", [0.98f, 0.1f, 0]), ("p1", [0, 1, 0]));
        await test.EmbedAsync(other, ("n1", [1, 0, 0]), ("n2", [1, 0.05f, 0]), ("b1", [0.98f, 0.1f, 0]), ("p1", [0, 1, 0]));

        // Two separate skips of the newsletter teach Taylor OS to keep it, and learn its vectors.
        for (var review = 0; review < InboxSenderPreference.LearnAfterDeclines; review++)
        {
            var plan = await test.BuildAsync(alias);
            var newsGroup = plan.Groups.Single(g => g.Sender.Contains("news@", StringComparison.Ordinal));
            await test.Store.ExcludeGroupAsync(test.Data.OwnerId, plan.Id, newsGroup.Key, false, default);
        }
        Assert.Equal(2, await test.CountKeepVectorsAsync(alias, "news@example.test"));

        // Exact patterns alone still suggest b1; meaning protects it as a close neighbour of the kept newsletter.
        Assert.Contains("b1", await test.IncludedAsync(await test.BuildAsync(alias)));
        Assert.Equal(["p1"], await test.IncludedAsync(await test.BuildAsync(alias, Semantic)));
        // Learning is per mailbox and per owner.
        Assert.Contains("b1", await test.IncludedAsync(await test.BuildAsync(other, Semantic)));
        await using (var db = await test.Data.Scoped.CreateDbContextAsync(test.Data.OtherOwnerId))
        {
            Assert.False(await db.InboxKeepVectors.AnyAsync());
        }

        Assert.True(await test.Store.ForgetSenderAsync(test.Data.OwnerId, alias, "news@example.test", default));
        Assert.Equal(0, await test.CountKeepVectorsAsync(alias, "news@example.test"));
        Assert.Contains("b1", await test.IncludedAsync(await test.BuildAsync(alias, Semantic)));
    }

    [PostgresFact]
    public async Task AlwaysKeepOnASemanticGroupKeepsOnlyTheShownSender()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias, (Message("b1", "Your bulletin"), MailSuggestion.Archive));
        await test.EmbedAsync(alias, ("n1", [1, 0, 0]), ("n2", [1, 0.05f, 0]), ("b1", [0.98f, 0.1f, 0]), ("p1", [0, 1, 0]));
        var plan = await test.BuildAsync(alias, Semantic);
        var news = plan.Groups.Single(g => g.DestinationId == CleanupGrouping.GmailArchive);
        Assert.Equal((3, "News <news@example.test>"), (news.Count, news.Sender));

        await test.Store.ExcludeGroupAsync(test.Data.OwnerId, plan.Id, news.Key, true, default);

        var preferences = await test.Store.ListPreferencesAsync(test.Data.OwnerId, alias, default);
        Assert.True(preferences.Single(p => p.SenderKey == "news@example.test").KeepAlways);
        var b1 = preferences.Single(p => p.SenderKey == "b1@example.test");
        Assert.Equal((false, 1), (b1.KeepAlways, b1.Declined));
    }

    [PostgresFact]
    public async Task AutomaticProtectionInAPreviewIsNotADecline()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias, (Message("b1", "Your bulletin"), MailSuggestion.Archive),
            (Message("b2", "Unrelated news") with { Sender = "Sender b1 <b1@example.test>" }, MailSuggestion.Delete));
        await test.EmbedAsync(alias, ("n1", [1, 0, 0]), ("n2", [0, 0, 1]), ("b1", [0.98f, 0.1f, 0]), ("b2", [0, 1, 0]), ("p1", [0, 0.2f, 1]));
        var plan = await test.BuildAsync(alias, Semantic);

        // Keeping the newsletter protects b1 as its neighbour; that's not the owner skipping b1's sender.
        Assert.True(await test.Store.KeepSenderAsync(test.Data.OwnerId, alias, "n1", default));
        Assert.DoesNotContain("b1", await test.IncludedAsync(plan));
        var b2 = plan.Groups.Single(g => g.Subject == "Unrelated news");
        await test.Store.ExcludeGroupAsync(test.Data.OwnerId, plan.Id, b2.Key, false, default);

        Assert.Equal(1, (await test.Store.ListPreferencesAsync(test.Data.OwnerId, alias, default))
            .Single(p => p.SenderKey == "b1@example.test").Declined);
    }

    [PostgresFact]
    public async Task KeepingASenderProtectsNeighboursInAnOpenSemanticPreviewAndAtApply()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias, (Message("b1", "Your bulletin"), MailSuggestion.Archive));
        await test.EmbedAsync(alias, ("n1", [1, 0, 0]), ("n2", [0, 0, 1]), ("b1", [0.98f, 0.1f, 0]), ("p1", [0, 1, 0]));
        // n2 isn't similar to n1, so b1 joins n1's group while the exact group stays the anchor.
        var plan = await test.BuildAsync(alias, Semantic);
        Assert.Equal(3, plan.Groups.Single(g => g.DestinationId == CleanupGrouping.GmailArchive).Count);

        var confirmed = await test.ConfirmAsync(plan.Id, plan.Digest);
        // After confirmation the owner keeps a sender whose mail is close to b1.
        Assert.True(await test.Store.KeepSenderAsync(test.Data.OwnerId, alias, "n1", default));
        Assert.Equal(1, await test.CountKeepVectorsAsync(alias, "news@example.test"));

        var (job, lease) = await test.ClaimAsync(JobKind.ApplyCleanupPlan);
        Assert.Equal(confirmed.Id, job.Id);
        var start = await test.Store.BeginApplyAsync(test.Data.OwnerId, job.Id, lease, default);
        Assert.Equal(["p1"], start.Items!.Select(i => i.MessageId));
        await using var db = await test.Data.Scoped.CreateDbContextAsync(test.Data.OwnerId);
        Assert.Equal("Similar to mail you chose to keep.",
            (await db.CleanupPlanItems.SingleAsync(i => i.PlanId == plan.Id && i.ProviderMessageId == "b1")).OutcomeReason);
    }

    private static readonly SemanticCleanupOptions Semantic = new("synthetic-model", 0.9);

    [PostgresFact]
    public async Task AnAgentProposalKeepsOnlyEligibleMailAndAppliesThroughTheSameConfirmedFlow()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias);

        // r1 needs the owner, h1 is handled, k1's sender is kept and "missing" isn't in the mailbox: all are dropped.
        // p1 was suggested for Trash, but the owner asked to archive it, so the agent's action wins.
        var (plan, dropped) = await test.ProposeAsync(alias,
            new CleanupProposalGroup(MailSuggestion.Delete, "Old newsletters, as you asked.", ["n1", "r1", "h1", "k1", "missing", "n1"]),
            new CleanupProposalGroup(MailSuggestion.Archive, "Promotions.", ["p1", "n1"]));

        Assert.Equal((CleanupPlanSource.Agent, 4 + 2), (plan.Source, dropped));
        Assert.Collection(plan.Groups,
            news => Assert.Equal((1, CleanupGrouping.GmailTrash, CleanupGrouping.AgentReason("Old newsletters, as you asked.")),
                (news.Count, news.DestinationId, news.MatchReason)),
            promo => Assert.Equal((1, CleanupGrouping.GmailArchive), (promo.Count, promo.DestinationId)));
        Assert.Equal(["n1", "p1"], await test.IncludedAsync(plan));

        // The proposal can only be applied after the owner confirms its exact digest; apply revalidates each item.
        await test.ConfirmAsync(plan.Id, plan.Digest);
        await test.Data.ClassifyAsync(test.Data.OwnerId, alias, ("p1", MailCategory.Reply, MailSuggestion.Delete));
        var (job, lease) = await test.ClaimAsync(JobKind.ApplyCleanupPlan);
        var start = await test.Store.BeginApplyAsync(test.Data.OwnerId, job.Id, lease, default);
        Assert.Equal((CleanupStartResult.Started, plan.Id, 1), (start.Result, start.PlanId, start.Skipped));
        Assert.Equal(["n1"], start.Items!.Select(i => i.MessageId));
        Assert.Equal(CleanupGrouping.GmailTrash, start.Items![0].DestinationId);
    }

    [PostgresFact]
    public async Task AgentToolsReadOnlyTheOwnersEligibleMailAndTheQueueChecksTheChat()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        await test.SeedStandardInboxAsync(alias);
        var mail = test.AgentMail;

        var all = await mail.ListGroupAsync(test.Data.OwnerId, alias, null, new CleanupAgentFilter(null, null, null), 50, default);
        Assert.Equal(3, all.Total);
        Assert.Equal(["n1", "n2", "p1"], all.Messages.Select(m => m.MessageId).Order());
        Assert.All(all.Messages, m => Assert.True(m.Preview.Length <= CleanupAgentStore.PreviewLength));

        var news = await mail.ListGroupAsync(test.Data.OwnerId, alias, null, new CleanupAgentFilter("news@example.test", "digest", null), 50, default);
        Assert.Equal(["n1", "n2"], news.Messages.Select(m => m.MessageId).Order());
        var domain = await mail.ListGroupAsync(test.Data.OwnerId, alias, null, new CleanupAgentFilter("@example.test", "%", null), 50, default);
        Assert.Equal(0, domain.Total);

        var senders = await mail.ListSendersAsync(test.Data.OwnerId, alias, null, 30, default);
        Assert.Equal(3, senders.Sum(s => s.Count));

        // r1 is nearest to n1 but needs the owner, so the one result is the nearest eligible message instead.
        await test.EmbedAsync(alias, ("n1", [1, 0, 0]), ("r1", [0.99f, 0.1f, 0]), ("n2", [0.9f, 0.4f, 0]), ("p1", [0, 1, 0]));
        var similar = Assert.Single(await mail.FindSimilarAsync(test.Data.OwnerId, alias, null, "n1", 1, default));
        Assert.Equal("n2", similar.MessageId);
        Assert.InRange(similar.Similarity!.Value, 0.9, 1);
        Assert.Empty(await mail.FindSimilarAsync(test.Data.OtherOwnerId, alias, null, "n1", 1, default));
        Assert.Empty((await mail.ListGroupAsync(test.Data.OtherOwnerId, alias, null, new CleanupAgentFilter(null, null, null), 50, default)).Messages);
        Assert.Empty(await mail.ListSendersAsync(test.Data.OtherOwnerId, alias, null, 30, default));

        await Assert.ThrowsAsync<InvalidOperationException>(() => test.EnqueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail",
            "Ask Copilot", Kind: JobKind.AgenticCleanupTurn, ConnectionAlias: alias)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.EnqueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail",
            "Ask Copilot", Kind: JobKind.AgenticCleanupTurn, ConnectionAlias: alias)
        { CleanupChat = new CleanupChatTurn(new string('a', CleanupChatTurn.MaxMessageLength + 1)) }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.EnqueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail",
            "Preview", Kind: JobKind.BuildCleanupPreview, ConnectionAlias: alias) { CleanupChat = new CleanupChatTurn("Archive.") }));
    }

    [PostgresFact]
    public async Task SavedInstructionsAreScopedToTheOwnerAndMailboxAndGoWithTheAccount()
    {
        await using var test = await CleanupTest.CreateAsync(postgres);
        var alias = await test.ConnectAsync("google", cleanup: true);
        var store = new CleanupInstructionStore(test.Data.Scoped, test.Clock);

        Assert.Equal(CleanupInstructionSaveResult.Saved, (await store.SaveAsync(test.Data.OwnerId, null, "Bank", "Keep my bank's mail.", default)).Result);
        test.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(CleanupInstructionSaveResult.Saved,
            (await store.SaveAsync(test.Data.OwnerId, alias, "News", "Archive newsletters\u0007after a week.", default)).Result);
        Assert.Equal(CleanupInstructionSaveResult.Invalid, (await store.SaveAsync(test.Data.OwnerId, alias, "Empty", "  ", default)).Result);
        Assert.Equal(CleanupInstructionSaveResult.MailboxNotFound, (await store.SaveAsync(test.Data.OtherOwnerId, alias, "X", "Y", default)).Result);

        var listed = await store.ListAsync(test.Data.OwnerId, alias, default);
        Assert.Equal([(null, "Keep my bank's mail."), (alias, "Archive newsletters after a week.")],
            listed.Select(i => (i.MailboxAlias, i.Text)));
        Assert.Empty(await store.ListAsync(test.Data.OtherOwnerId, alias, default));
        Assert.False(await store.DeleteAsync(test.Data.OtherOwnerId, listed[0].Id, default));

        for (var i = 1; i < CleanupInstruction.MaxPerScope; i++)
        {
            Assert.Equal(CleanupInstructionSaveResult.Saved, (await store.SaveAsync(test.Data.OwnerId, alias, $"Rule {i}", $"Rule {i}.", default)).Result);
        }
        Assert.Equal(CleanupInstructionSaveResult.LimitReached, (await store.SaveAsync(test.Data.OwnerId, alias, "One more", "One more.", default)).Result);

        // Disconnecting the mailbox removes its own instructions; those for every mailbox stay.
        Assert.Equal("google", await test.Data.Accounts.RemoveAsync(test.Data.OwnerId, alias, default));
        Assert.Equal(["Keep my bank's mail."], (await store.ListAsync(test.Data.OwnerId, alias, default)).Select(i => i.Text));
    }

    private sealed class CleanupTest(InboxDataTest data) : IAsyncDisposable
    {
        public InboxDataTest Data { get; } = data;
        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        public CleanupPlanStore Store => new(Data.Scoped, Clock);

        private PostgresJobQueue Queue => new(Data.Scoped, Options.Create(new JobRunnerOptions { MaxConcurrency = 8 }),
            new JobSignals(), new ProtectedCache(new EphemeralDataProtectionProvider()),
            new OwnerChanges(Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance), Clock);

        public static async Task<CleanupTest> CreateAsync(PostgresFixture postgres) => new(await InboxDataTest.CreateAsync(postgres));

        public async Task<string> ConnectAsync(string provider, bool cleanup)
        {
            var subject = $"alice-{provider}";
            Assert.Equal("connected", await Data.Accounts.SaveAsync(Data.OwnerId, provider, null,
                new ProviderAccount(subject, $"{subject}@example.test"),
                new DelegatedTokens("synthetic-access", "synthetic-refresh", DateTimeOffset.UtcNow.AddHours(1), "synthetic-client"),
                default, cleanupEnabled: cleanup));
            return (await Data.Accounts.ListAsync(Data.OwnerId, default)).Single(a => a.Provider == provider).Id;
        }

        /// <summary>
        /// Two newsletter issues that share a sender and normalized subject, a promotion, and three messages cleanup must
        /// leave alone: one that needs the owner, one already handled and one from a sender the owner keeps.
        /// </summary>
        public async Task SeedStandardInboxAsync(string alias, params (InboxMessage Message, MailSuggestion Suggestion)[] extra)
        {
            await Data.SeedAsync(Data.OwnerId, alias, [
                Message("n1", "Re: Weekly digest 12") with { Sender = "News <news@example.test>" },
                Message("n2", "Weekly digest 13") with { Sender = "News <NEWS@example.test>" },
                Message("p1", "Sale ends today"),
                Message("r1", "Can you review this?") with { Sender = "News <news@example.test>" },
                Message("h1", "Old newsletter"),
                Message("k1", "Family photos"),
                .. extra.Select(e => e.Message)]);
            await Data.ClassifyAsync(Data.OwnerId, alias, [("n1", MailCategory.None, MailSuggestion.Archive),
                ("n2", MailCategory.None, MailSuggestion.Archive), ("p1", MailCategory.None, MailSuggestion.Delete),
                ("r1", MailCategory.Reply, MailSuggestion.Archive), ("h1", MailCategory.None, MailSuggestion.Archive),
                ("k1", MailCategory.None, MailSuggestion.Delete), .. extra.Select(e => (e.Message.Id, MailCategory.None, e.Suggestion))]);
            Assert.True(await Data.Inbox.SetHandledAsync(Data.OwnerId, alias, "h1", true, default));
            Assert.True(await Store.KeepSenderAsync(Data.OwnerId, alias, "k1", default));
        }

        /// <summary>Saves synthetic vectors for the current content of messages, as the embedding job would.</summary>
        public async Task EmbedAsync(string alias, params (string Id, float[] Vector)[] vectors)
        {
            await using var db = await Data.Scoped.CreateDbContextAsync(Data.OwnerId);
            foreach (var (id, vector) in vectors)
            {
                var message = await db.InboxMessages.SingleAsync(m => m.MailboxAlias == alias && m.ProviderMessageId == id);
                db.MessageEmbeddings.Add(new MessageEmbedding
                {
                    OwnerId = Data.OwnerId, MailboxAlias = alias, ProviderMessageId = id, Model = Semantic.Model,
                    Dimensions = vector.Length, ContentVersion = message.ContentVersion, Vector = new Pgvector.Vector(vector)
                });
            }
            await db.SaveChangesAsync();
        }

        public async Task<List<string>> IncludedAsync(CleanupPlanView plan)
        {
            await using var db = await Data.Scoped.CreateDbContextAsync(Data.OwnerId);
            return await db.CleanupPlanItems.Where(i => i.PlanId == plan.Id && !i.Excluded)
                .OrderBy(i => i.ProviderMessageId).Select(i => i.ProviderMessageId).ToListAsync();
        }

        public async Task<int> CountKeepVectorsAsync(string alias, string sender)
        {
            await using var db = await Data.Scoped.CreateDbContextAsync(Data.OwnerId);
            return await db.InboxKeepVectors.CountAsync(k => k.MailboxAlias == alias && k.SenderKey == sender);
        }

        public async Task<(CleanupBuildResult Result, CleanupPlanView? Plan)> TryBuildAsync(string alias, SemanticCleanupOptions? semantic = null)
        {
            var queued = await Queue.EnqueueAsync(Data.OwnerId, new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail", "Preview",
                Kind: JobKind.BuildCleanupPreview, ConnectionAlias: alias), replaySafe: true, default);
            var (job, lease) = await ClaimAsync(JobKind.BuildCleanupPreview);
            Assert.Equal(queued.Id, job.Id);
            var revision = (await Data.Accounts.GetGrantAsync(Data.OwnerId, alias, default))!.Revision;
            var result = await Store.BuildAsync(Data.OwnerId, alias, job.Id, revision, lease, default, semantic);
            await FinishAsync(job, result.Result == CleanupBuildResult.Saved ? WorkItemStatus.Completed : WorkItemStatus.Failed);
            return result;
        }

        public async Task<CleanupPlanView> BuildAsync(string alias, SemanticCleanupOptions? semantic = null)
        {
            var (result, plan) = await TryBuildAsync(alias, semantic);
            Assert.Equal(CleanupBuildResult.Saved, result);
            return Assert.IsType<CleanupPlanView>(plan);
        }

        public CleanupAgentStore AgentMail => new(Data.Scoped, new ProtectedCache(new EphemeralDataProtectionProvider()));

        /// <summary>Runs an agentic cleanup turn's save step under a real AgenticCleanupTurn job lease.</summary>
        public async Task<(CleanupPlanView Plan, int Dropped)> ProposeAsync(string alias, params CleanupProposalGroup[] groups)
        {
            var queued = await Queue.EnqueueAsync(Data.OwnerId, new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail", "Ask Copilot",
                Kind: JobKind.AgenticCleanupTurn, ConnectionAlias: alias) { CleanupChat = new CleanupChatTurn("Archive newsletters.") },
                replaySafe: true, default);
            var (job, lease) = await ClaimAsync(JobKind.AgenticCleanupTurn);
            Assert.Equal(queued.Id, job.Id);
            var revision = (await Data.Accounts.GetGrantAsync(Data.OwnerId, alias, default))!.Revision;
            var (result, plan, dropped) = await Store.SaveProposalAsync(Data.OwnerId, alias, job.Id, revision, lease, groups, default);
            Assert.Equal(CleanupBuildResult.Saved, result);
            await FinishAsync(job, WorkItemStatus.Completed);
            return (Assert.IsType<CleanupPlanView>(plan), dropped);
        }

        public Task<JobSnapshot> EnqueueAsync(TabWorkRequest request) => Queue.EnqueueAsync(Data.OwnerId, request, replaySafe: true, default);

        public Task<JobSnapshot> ConfirmAsync(Guid planId, string digest, Guid? owner = null) =>
            Queue.EnqueueAsync(owner ?? Data.OwnerId, new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail", "Apply cleanup",
                Kind: JobKind.ApplyCleanupPlan, PreviewJobId: planId, ConfirmationDigest: digest), replaySafe: false, default);

        public async Task<(JobSnapshot Job, JobLease Lease)> ClaimAsync(JobKind kind)
        {
            var claimed = Assert.IsType<JobSnapshot>(await Data.SystemJobs.ClaimAsync(default));
            Assert.Equal(kind, claimed.Kind);
            return (claimed, new JobLease(Data.OwnerId, claimed.Id, claimed.LeaseToken));
        }

        public async Task FinishAsync(JobSnapshot job, WorkItemStatus status)
        {
            if (job.LeaseToken is null)
            {
                job = Assert.IsType<JobSnapshot>(await Data.SystemJobs.ClaimAsync(default));
            }
            Assert.True(await Queue.FinishAsync(job, status, "Done.", null, null, TimeSpan.Zero, default));
        }

        public async Task<IReadOnlyList<InboxMessageView>> GroupAsync(string alias, InboxGroup group) =>
            (await Data.Inbox.GetOverviewAsync(Data.OwnerId, new InboxQuery(Mailbox: alias), default)).Group(group).Messages;

        public ValueTask DisposeAsync() => Data.DisposeAsync();
    }
}
