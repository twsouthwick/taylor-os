using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// Cleanup previews, confirmation and apply through <c>AddMail()</c>: what a preview may include, which confirmation is
/// accepted, and the checks that run before each provider write.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class CleanupScenarioTests(PostgresFixture postgres)
{
    [PostgresTheory]
    [InlineData(MailSuggestion.Archive, GmailCleanupDestination.Archive, "Remove label")]
    [InlineData(MailSuggestion.Delete, GmailCleanupDestination.Trash, null)]
    public async Task CleanupUsesTheConfirmedFolderAndSkipsMessagesThatLeftIt(MailSuggestion action,
        string expectedDestination, string? folderLabel)
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = MailFolderSyncScenarioTests.FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        var selection = test.Alice.GetRequiredService<ITayOsUser>().Mail.FolderSelection;
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "receipts", true, default));
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "archive", true, default));
        folders.Add("receipts", InboxDatabaseTest.Message("keep", "Old receipt"),
            InboxDatabaseTest.Message("stale", "Stale receipt"), InboxDatabaseTest.Message("moved", "Moved receipt"));
        await test.SyncAsync(test.OwnerId, alias);
        await test.ClassifyAsync(test.OwnerId, alias, ("keep", MailCategory.None, action),
            ("stale", MailCategory.None, action), ("moved", MailCategory.None, action));
        var plan = await PreviewAsync(test, alias);
        Assert.Equal(3, plan.Included);
        Assert.All(plan.Groups, g => Assert.Equal(("Receipts", folderLabel), (g.SourceFolderName, g.FolderDestinationLabel)));
        Assert.Empty(test.Provider.FolderMoveRequests);

        // One move is detected by sync. The other is only detected at the provider after the plan is approved.
        folders.Move("receipts", "archive", "moved");
        folders.Add("archive", InboxDatabaseTest.Message("keep", "Old receipt"));
        await test.SyncAsync(test.OwnerId, alias);
        var before = (await test.Inbox.GetOverviewAsync(new(), default)).Messages.Single(m => m.MessageId == "keep");
        Assert.Equal("Receipts", before.FolderName);
        folders.Remove("receipts", "stale");
        test.Provider.MoveFromFolder = (id, source, destination) =>
        {
            Assert.Equal(("receipts", expectedDestination), (source, destination));
            if (id == "stale") return CleanupWriteResult.NotInExpectedFolder;
            Assert.Equal("keep", id);
            folders.Remove(source, id);
            return CleanupWriteResult.Moved;
        };

        var outcome = await RunApplyAsync(test, alias, plan, plan.Digest);
        Assert.Contains("Moved 1, skipped 2, failed 0", outcome.Message);
        Assert.Equal(["keep", "stale"], test.Provider.FolderMoveRequests.Select(w => w.MessageId).Order());
        Assert.Empty(test.Provider.AttemptedWrites);
        var browsing = test.Alice.GetRequiredService<ITayOsUser>().Mail.Folders;
        Assert.Null(await browsing.ReadPreviewAsync(new(alias, "receipts"), "keep", default));
        Assert.NotNull(await browsing.ReadPreviewAsync(new(alias, "archive"), "moved", default));
        var inbox = await test.Inbox.GetOverviewAsync(new(), default);
        if (action == MailSuggestion.Archive)
        {
            Assert.NotNull(await browsing.ReadPreviewAsync(new(alias, "archive"), "keep", default));
            var archived = inbox.Messages.Single(m => m.MessageId == "keep");
            Assert.Equal(("Archive", before.ContentVersion + 1), (archived.FolderName, archived.ContentVersion));
        }
        else
        {
            Assert.Null(await browsing.ReadPreviewAsync(new(alias, "archive"), "keep", default));
            Assert.DoesNotContain(inbox.Messages, m => m.MessageId == "keep");
        }
    }

    [PostgresFact]
    public async Task AThirdProviderSuppliesThreadSourceAndCleanupDestinations()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, includeSyntheticProvider: true);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "fake", "alice-third-provider", cleanup: true);
        var received = test.Alice.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(-1);
        await test.SeedAsync(test.OwnerId, alias, InboxDatabaseTest.Message("archive", "File me") with { ReceivedAt = received },
            InboxDatabaseTest.Message("delete", "Bin me") with { ReceivedAt = received });
        await test.ClassifyAsync(test.OwnerId, alias, ("archive", MailCategory.None, MailSuggestion.Archive),
            ("delete", MailCategory.None, MailSuggestion.Delete));

        var threads = await test.Alice.GetRequiredService<ITayOsUser>().Mail.Threads.ListRecentThreadsAsync(new(), default);
        var connection = Assert.Single(threads.Connections);
        Assert.Equal((alias, "Synthetic mail", "alice-third-provider@example.test"),
            (connection.Alias, connection.Source.Label, connection.DisplayName));
        Assert.Equal(2, threads.Threads.Count);
        Assert.All(threads.Threads, thread => Assert.Equal(connection, thread.Connection));

        var plan = await PreviewAsync(test, alias);
        var saved = Assert.IsType<CleanupPlanView>(await Plans(test).GetAsync(plan.Id, default));
        Assert.Equal([("file-away", "File away"), ("recoverable-bin", "Move to recoverable bin")],
            saved.Groups.Select(g => (g.DestinationId, g.DestinationLabel)).Order());
        Assert.Empty(test.Provider.AttemptedWrites);

        var outcome = await RunApplyAsync(test, alias, saved, saved.Digest);
        Assert.Contains("Moved 2, skipped 0, failed 0", outcome.Message);
        Assert.Equal([("archive", "file-away"), ("delete", "recoverable-bin")],
            test.Provider.AttemptedWrites.Select(w => (w.MessageId, w.Destination)).Order());
        Assert.Empty((await test.Inbox.GetOverviewAsync(new(), default)).Messages);
    }

    [PostgresFact]
    public async Task APreviewGroupsSuggestedCleanupAndNeverIncludesNeedsYouHandledOrKeptMail()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        var (withoutCleanup, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook");
        await SeedStandardAsync(test, test.OwnerId, alias);
        await SeedStandardAsync(test, test.OwnerId, withoutCleanup);

        var plan = await PreviewAsync(test, alias);

        Assert.Equal((CleanupPlanStatus.Prepared, CleanupPlanSource.Suggestions), (plan.Status, plan.Source));
        Assert.Collection(plan.Groups, news =>
        {
            Assert.Equal((2, GmailCleanupDestination.Archive, false), (news.Count, news.DestinationId, news.Excluded));
            Assert.Equal("News <news@example.test>", news.Sender);
        }, promo => Assert.Equal((1, GmailCleanupDestination.Trash), (promo.Count, promo.DestinationId)));
        Assert.Equal(TimeSpan.FromMinutes(10), plan.ExpiresAtUtc - plan.CreatedAtUtc);
        Assert.Empty(test.Provider.AttemptedWrites);

        // Applying it moves exactly the three suggested messages.
        await RunApplyAsync(test, alias, plan, plan.Digest);
        Assert.Equal([("n1", GmailCleanupDestination.Archive), ("n2", GmailCleanupDestination.Archive), ("p1", GmailCleanupDestination.Trash)],
            test.Provider.AttemptedWrites.Select(w => (w.MessageId, w.Destination)).Order());

        // Cleanup needs the owner's explicit opt-in for the account.
        var refused = await test.Orchestrator.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail", "Preview",
            Kind: MailJobKinds.BuildCleanupPreview, ConnectionAlias: withoutCleanup));
        var failure = await Assert.ThrowsAsync<JobFailedException>(() => test.RunAsync(Guid.Parse(refused.Id)));
        Assert.Equal("cleanup_not_enabled", failure.ErrorCode);
        Assert.Null(await Plans(test).GetLatestAsync(withoutCleanup, default));
    }

    [PostgresFact]
    public async Task OnlyTheOwnersExactUnexpiredPreviewCanBeConfirmedAndOnlyOnce()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plans = Plans(test);
        var plan = await PreviewAsync(test, alias);
        var bobJobs = test.Bob.GetRequiredService<ITayOsUser>().Jobs;

        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(Apply(alias, plan, "not-the-digest")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => bobJobs.QueueAsync(Apply(alias, plan, plan.Digest)));
        Assert.Null(await test.Bob.GetRequiredService<ITayOsUser>().Mail.CleanupPlans.ExcludeGroupAsync(plan.Id, plan.Groups[0].Key, false, default));

        // Skipping a group changes what would move, so the earlier digest no longer confirms it.
        var promo = plan.Groups.Single(g => g.DestinationId == GmailCleanupDestination.Trash);
        var changed = Assert.IsType<CleanupPlanView>(await plans.ExcludeGroupAsync(plan.Id, promo.Key, false, default));
        Assert.NotEqual(plan.Digest, changed.Digest);
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(Apply(alias, plan, plan.Digest)));

        var jobs = await Task.WhenAll(test.Orchestrator.QueueAsync(Apply(alias, plan, changed.Digest)),
            test.Orchestrator.QueueAsync(Apply(alias, plan, changed.Digest)));
        Assert.Equal(jobs[0].Id, jobs[1].Id);
        Assert.Equal((MailJobKinds.ApplyCleanupPlan, alias), (jobs[0].Kind, jobs[0].ConnectionAlias));
        var confirmed = Assert.IsType<CleanupPlanView>(await plans.GetLatestAsync(alias, default));
        Assert.Equal(CleanupPlanStatus.Confirmed, confirmed.Status);
        // A confirmed plan can no longer be edited.
        Assert.Null(await plans.ExcludeGroupAsync(plan.Id, confirmed.Groups[0].Key, false, default));

        // The apply job ends without applying anything; confirming again returns it rather than queueing another.
        var job = await test.ClaimAsync(Guid.Parse(jobs[0].Id));
        Assert.True(await test.System.GetRequiredService<IJobLeaseStore>().FinishAsync(job, WorkItemStatus.Completed, "Done.", null,
            new JobResult([], [], 1, 0), TimeSpan.Zero, default));
        var replay = await test.Orchestrator.QueueAsync(Apply(alias, plan, changed.Digest));
        Assert.Equal((jobs[0].Id, WorkItemStatus.Completed), (replay.Id, replay.Status));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(Apply(alias, plan, plan.Digest)));
        Assert.DoesNotContain(await test.Orchestrator.GetAllAsync(), j => j.Status == WorkItemStatus.Queued);

        // The plan is finalized rather than shown as still running, and nothing moved.
        var orphaned = Assert.IsType<CleanupPlanView>(await plans.GetLatestAsync(alias, default));
        Assert.Equal(CleanupPlanStatus.Applied, orphaned.Status);
        Assert.All(orphaned.Groups.Where(g => !g.Excluded), g => Assert.Equal((0, g.Count), (g.Moved, g.Skipped)));
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task AnExpiredOrSupersededPreviewCannotBeConfirmed()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services => services.AddSingleton<TimeProvider>(clock));
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var first = await PreviewAsync(test, alias);
        var second = await PreviewAsync(test, alias);

        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(Apply(alias, first, first.Digest)));

        clock.Advance(second.ExpiresAtUtc - second.CreatedAtUtc);
        Assert.Equal(CleanupPlanStatus.Expired, (await Plans(test).GetLatestAsync(alias, default))!.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(Apply(alias, second, second.Digest)));
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task ReconnectingExpiresTheConfirmedPlanBeforeAnythingMoves()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plan = await PreviewAsync(test, alias);
        var apply = await test.Orchestrator.QueueAsync(Apply(alias, plan, plan.Digest));

        Assert.Equal("reconnected", await ReconnectAsync(test, ConnectedAccountProviders.Google, alias, "alice"));

        Assert.Equal(CleanupPlanStatus.Expired, (await Plans(test).GetLatestAsync(alias, default))!.Status);
        Assert.Null(await test.Orchestrator.GetByIdAsync(apply.Id));
        Assert.Equal(ConnectedAccountAccess.MailRead, (await test.Alice.GetRequiredService<AccountConnections>()
            .GetGrantAsync(alias, default))!.Access);
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(Apply(alias, plan, plan.Digest)));
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task ApplyRevalidatesEveryItemRecordsPartialResultsAndRunsOnce()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plans = Plans(test);
        var plan = await PreviewAsync(test, alias);
        var apply = await test.Orchestrator.QueueAsync(Apply(alias, plan, plan.Digest));
        // After confirmation n2 starts needing the owner, so it must not move, and the provider fails to move p1.
        await test.ClassifyAsync(test.OwnerId, alias, ("n2", MailCategory.Reply, MailSuggestion.Archive));
        test.Provider.MoveResults["p1"] = CleanupWriteResult.Failed;

        var outcome = await test.RunAsync(Guid.Parse(apply.Id));

        Assert.Equal("Moved 1, skipped 1, failed 1. Nothing was sent or permanently deleted.", outcome.Message);
        Assert.Equal(["n1", "p1"], test.Provider.AttemptedWrites.Select(w => w.MessageId).Order());
        var finished = Assert.IsType<CleanupPlanView>(await plans.GetAsync(plan.Id, default));
        Assert.Equal(CleanupPlanStatus.Applied, finished.Status);
        var news = finished.Groups.Single(g => g.DestinationId == GmailCleanupDestination.Archive);
        Assert.Equal((1, 1, 0, 0), (news.Moved, news.Skipped, news.Failed, news.Unknown));
        var promo = finished.Groups.Single(g => g.DestinationId == GmailCleanupDestination.Trash);
        Assert.Equal((0, 0, 1, 0), (promo.Moved, promo.Skipped, promo.Failed, promo.Unknown));
        var remaining = await AllMessagesAsync(test, alias);
        Assert.DoesNotContain("n1", remaining);
        Assert.Contains("p1", remaining);
        Assert.Equal(1, (await plans.ListPreferencesAsync(alias, default)).Single(p => p.SenderKey == "news@example.test").Approved);

        // Confirming again returns the finished job; nothing is attempted twice.
        Assert.Equal(apply.Id, (await test.Orchestrator.QueueAsync(Apply(alias, plan, plan.Digest))).Id);
        Assert.Equal(2, test.Provider.AttemptedWrites.Count);

        // A write whose outcome is unknown stops the run and reads as unknown rather than moved.
        test.Provider.MoveResults["p1"] = CleanupWriteResult.Unknown;
        var retry = await PreviewAsync(test, alias);
        Assert.Equal(1, retry.Included);
        var unknown = await RunApplyAsync(test, alias, retry, retry.Digest);
        Assert.StartsWith("Cleanup stopped early", unknown.Message, StringComparison.Ordinal);
        Assert.Equal((0, 0, 0, 1), Assert.Single((await plans.GetAsync(retry.Id, default))!.Groups,
            g => !g.Excluded) is var g ? (g.Moved, g.Skipped, g.Failed, g.Unknown) : default);
        Assert.Contains("p1", await AllMessagesAsync(test, alias));
    }

    [PostgresFact]
    public async Task KeepingASenderDropsAllItsGroupsAndEachWriteRechecksTheMessage()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias,
            (InboxDatabaseTest.Message("n3", "Event invite") with { Sender = "News <news@example.test>" }, MailSuggestion.Delete));
        var plans = Plans(test);
        var plan = await PreviewAsync(test, alias);
        Assert.Equal(2, plan.Groups.Count(g => g.Sender.Contains("news@", StringComparison.Ordinal)));

        var archive = plan.Groups.Single(g => g.DestinationId == GmailCleanupDestination.Archive);
        var kept = Assert.IsType<CleanupPlanView>(await plans.ExcludeGroupAsync(plan.Id, archive.Key, true, default));
        Assert.All(kept.Groups.Where(g => g.Sender.Contains("news@", StringComparison.Ordinal)), g => Assert.True(g.Excluded));
        Assert.Equal(1, kept.Included);
        Assert.True((await plans.ListPreferencesAsync(alias, default)).Single(p => p.SenderKey == "news@example.test").KeepAlways);
        await RunApplyAsync(test, alias, plan, kept.Digest);
        Assert.Equal(("p1", GmailCleanupDestination.Trash), Assert.Single(test.Provider.AttemptedWrites) is var w ? (w.MessageId, w.Destination) : default);

        // Each write rechecks its message: mail the owner handles while the run is under way is skipped.
        var (other, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, other);
        var second = await PreviewAsync(test, other);
        Assert.Equal(3, second.Included);
        var handled = new List<string>();
        test.Provider.BeforeMove = async (messageId, ct) =>
        {
            if (handled.Count == 0)
            {
                foreach (var id in new[] { "n1", "n2", "p1" }.Where(id => id != messageId))
                {
                    Assert.True(await test.Inbox.SetHandledAsync(other, id, true, ct));
                    handled.Add(id);
                }
            }
        };
        var outcome = await RunApplyAsync(test, other, second, second.Digest);

        Assert.Equal("Moved 1, skipped 2, failed 0. Nothing was sent or permanently deleted.", outcome.Message);
        Assert.Equal(2, test.Provider.AttemptedWrites.Count);
        var finished = (await plans.GetAsync(second.Id, default))!.Groups;
        Assert.Equal((1, 2), (finished.Sum(g => g.Moved), finished.Sum(g => g.Skipped)));
    }

    [PostgresFact]
    public async Task KeepAndLearnedRulesArePerMailboxAndCanBeForgottenOrReset()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (gmail, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        var (outlook, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, gmail);
        await SeedStandardAsync(test, test.OwnerId, outlook);
        var plans = Plans(test);

        // Two separate skips of the newsletter teach Taylor OS to keep it.
        for (var declines = 0; declines < 2; declines++)
        {
            var plan = await PreviewAsync(test, gmail);
            var news = plan.Groups.Single(g => g.Sender.Contains("news@", StringComparison.Ordinal));
            await plans.ExcludeGroupAsync(plan.Id, news.Key, false, default);
        }

        var learned = Assert.Single(await plans.ListPreferencesAsync(gmail, default), p => p.SenderKey == "news@example.test");
        Assert.Equal((false, true, 2), (learned.KeepAlways, learned.Learned, learned.Declined));
        Assert.DoesNotContain((await PreviewAsync(test, gmail)).Groups, g => g.Sender.Contains("news@", StringComparison.Ordinal));
        Assert.Contains((await PreviewAsync(test, outlook)).Groups, g => g.Sender.Contains("news@", StringComparison.Ordinal));
        Assert.Contains(await GroupAsync(test, gmail, InboxGroup.LeftAlone),
            m => m.MessageId == "n1" && m.LeftAloneReason!.Contains("declined", StringComparison.Ordinal));
        Assert.DoesNotContain(await GroupAsync(test, outlook, InboxGroup.LeftAlone), m => m.MessageId == "n1");

        Assert.True(await plans.ForgetSenderAsync(gmail, "news@example.test", default));
        Assert.Contains(await GroupAsync(test, gmail, InboxGroup.SuggestedCleanup), m => m.MessageId == "n1");

        Assert.True(await plans.KeepSenderAsync(gmail, "p1", default));
        Assert.Contains(await GroupAsync(test, gmail, InboxGroup.LeftAlone), m => m.MessageId == "p1" && m.LeftAloneReason is not null);
        // Another owner can't keep, forget or reset this owner's senders.
        var bobPlans = test.Bob.GetRequiredService<ITayOsUser>().Mail.CleanupPlans;
        Assert.False(await bobPlans.KeepSenderAsync(gmail, "n1", default));
        Assert.False(await bobPlans.ForgetSenderAsync(gmail, "p1@example.test", default));
        Assert.Equal(0, await bobPlans.ResetPreferencesAsync(gmail, default));
        Assert.Empty(await bobPlans.ListPreferencesAsync(gmail, default));

        Assert.Equal(2, await plans.ResetPreferencesAsync(gmail, default));
        Assert.Empty(await plans.ListPreferencesAsync(gmail, default));
        Assert.Contains(await GroupAsync(test, gmail, InboxGroup.SuggestedCleanup), m => m.MessageId == "p1");
        Assert.NotEmpty(await plans.ListPreferencesAsync(outlook, default));
    }

    [PostgresFact]
    public async Task SkippingTwoGroupsInOnePreviewCountsAsOneDecline()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias,
            (InboxDatabaseTest.Message("n3", "Event invite") with { Sender = "News <news@example.test>" }, MailSuggestion.Delete));
        var plans = Plans(test);
        var plan = await PreviewAsync(test, alias);

        foreach (var group in plan.Groups.Where(g => g.Sender.Contains("news@", StringComparison.Ordinal)).ToList())
        {
            await plans.ExcludeGroupAsync(plan.Id, group.Key, false, default);
        }

        var news = Assert.Single(await plans.ListPreferencesAsync(alias, default), p => p.SenderKey == "news@example.test");
        Assert.Equal((1, false), (news.Declined, news.Learned));
    }

    [PostgresFact]
    public async Task ASemanticPreviewJoinsGroupsBySimilarMeaningAndAlwaysKeepKeepsOnlyTheShownSender()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services =>
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(Newsletters()));
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias, (InboxDatabaseTest.Message("b1", "Your bulletin"), MailSuggestion.Archive));
        await EmbedAsync(test, test.OwnerId);
        var plans = Plans(test);

        var plan = await PreviewAsync(test, alias);

        Assert.Equal(2, plan.Groups.Count);
        var news = plan.Groups.Single(g => g.DestinationId == GmailCleanupDestination.Archive);
        Assert.Equal((3, "News <news@example.test>"), (news.Count, news.Sender));
        Assert.Contains("1 more is similar in meaning", news.MatchReason, StringComparison.Ordinal);

        await plans.ExcludeGroupAsync(plan.Id, news.Key, true, default);

        var preferences = await plans.ListPreferencesAsync(alias, default);
        Assert.True(preferences.Single(p => p.SenderKey == "news@example.test").KeepAlways);
        var b1 = preferences.Single(p => p.SenderKey == "b1@example.test");
        Assert.Equal((false, 1), (b1.KeepAlways, b1.Declined));
    }

    [PostgresFact]
    public async Task LearnedKeepsProtectCloseNeighboursPerMailboxUntilTheSenderIsForgotten()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services =>
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(Newsletters()));
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        var (other, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        await EmbedAsync(test, test.OwnerId);
        await SeedStandardAsync(test, test.OwnerId, other, (InboxDatabaseTest.Message("b1", "Your bulletin"), MailSuggestion.Archive));
        await EmbedAsync(test, test.OwnerId);
        var plans = Plans(test);

        // Two separate skips of the newsletter teach Taylor OS to keep it, along with what its mail means.
        for (var review = 0; review < 2; review++)
        {
            var plan = await PreviewAsync(test, alias);
            await plans.ExcludeGroupAsync(plan.Id, plan.Groups.Single(g => g.Sender.Contains("news@", StringComparison.Ordinal)).Key,
                false, default);
        }

        // A bulletin from another sender arrives; meaning protects it as a close neighbour of the kept newsletter.
        test.Provider.Deliver(mailbox, InboxDatabaseTest.Message("b1", "Your bulletin"));
        await test.SyncAsync(test.OwnerId, alias);
        await test.ClassifyAsync(test.OwnerId, alias, ("b1", MailCategory.None, MailSuggestion.Archive));
        await EmbedAsync(test, test.OwnerId);
        var protectedPlan = await PreviewAsync(test, alias);
        Assert.Equal("Sender p1 <p1@example.test>", Assert.Single(protectedPlan.Groups).Sender);
        Assert.Equal(1, protectedPlan.Included);

        // Learning is per mailbox.
        Assert.Equal(3, (await PreviewAsync(test, other)).Groups.Single(g => g.Sender.Contains("news@", StringComparison.Ordinal)).Count);

        Assert.True(await plans.ForgetSenderAsync(alias, "news@example.test", default));
        var forgotten = await PreviewAsync(test, alias);
        Assert.Equal(3, forgotten.Groups.Single(g => g.DestinationId == GmailCleanupDestination.Archive).Count);
    }

    [PostgresFact]
    public async Task KeepingASenderProtectsNeighboursInAnOpenSemanticPreviewAndAtApplyWithoutCountingAsADecline()
    {
        // n2 isn't similar to n1, so b1 joins n1's group while the exact group stays the anchor.
        var embeddings = new KeywordEmbeddings(("digest 12", Axis(0)), ("bulletin", [0.98f, 0.1f]), ("Sale", Axis(1)));
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services =>
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings));
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias, (InboxDatabaseTest.Message("b1", "Your bulletin"), MailSuggestion.Archive),
            (InboxDatabaseTest.Message("b2", "Unrelated news") with { Sender = "Sender b1 <b1@example.test>" }, MailSuggestion.Delete));
        await EmbedAsync(test, test.OwnerId);
        var plans = Plans(test);
        var plan = await PreviewAsync(test, alias);
        Assert.Equal(3, plan.Groups.Single(g => g.DestinationId == GmailCleanupDestination.Archive).Count);

        // Keeping the newsletter protects b1 as its neighbour; that isn't the owner skipping b1's sender.
        Assert.True(await plans.KeepSenderAsync(alias, "n1", default));
        var b2 = plan.Groups.Single(g => g.Subject == "Unrelated news");
        var edited = Assert.IsType<CleanupPlanView>(await plans.ExcludeGroupAsync(plan.Id, b2.Key, false, default));
        Assert.Equal(1, (await plans.ListPreferencesAsync(alias, default)).Single(p => p.SenderKey == "b1@example.test").Declined);

        await RunApplyAsync(test, alias, plan, edited.Digest);

        Assert.Equal("p1", Assert.Single(test.Provider.AttemptedWrites).MessageId);
        Assert.Contains(await AllMessagesAsync(test, alias), id => id == "b1");
    }

    [PostgresFact]
    public async Task SavedInstructionsAreScopedToTheOwnerAndMailboxAndGoWithTheAccount()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services => services.AddSingleton<TimeProvider>(clock));
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        var store = test.Alice.GetRequiredService<ITayOsUser>().Mail.CleanupInstructions;
        var otherStore = test.Bob.GetRequiredService<ITayOsUser>().Mail.CleanupInstructions;

        Assert.Equal(CleanupInstructionSaveResult.Saved, (await store.SaveAsync(null, "Bank", "Keep my bank's mail.", default)).Result);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(CleanupInstructionSaveResult.Saved,
            (await store.SaveAsync(alias, "News", "Archive newsletters\u0007after a week.", default)).Result);
        Assert.Equal(CleanupInstructionSaveResult.Invalid, (await store.SaveAsync(alias, "Empty", "  ", default)).Result);
        Assert.Equal(CleanupInstructionSaveResult.MailboxNotFound, (await otherStore.SaveAsync(alias, "X", "Y", default)).Result);

        var listed = await store.ListAsync(alias, default);
        Assert.Equal([(null, "Keep my bank's mail."), (alias, "Archive newsletters after a week.")],
            listed.Select(i => (i.MailboxAlias, i.Text)));
        Assert.Empty(await otherStore.ListAsync(alias, default));
        Assert.False(await otherStore.DeleteAsync(listed[0].Id, default));

        for (var i = 1; i < 20; i++)
        {
            Assert.Equal(CleanupInstructionSaveResult.Saved, (await store.SaveAsync(alias, $"Rule {i}", $"Rule {i}.", default)).Result);
        }
        Assert.Equal(CleanupInstructionSaveResult.LimitReached, (await store.SaveAsync(alias, "One more", "One more.", default)).Result);

        // Disconnecting the mailbox removes its own instructions; those for every mailbox stay.
        Assert.Equal(ConnectedAccountProviders.Google, await test.Alice.GetRequiredService<AccountConnections>().RemoveAsync(alias, default));
        Assert.Equal(["Keep my bank's mail."], (await store.ListAsync(alias, default)).Select(i => i.Text));
    }

    [PostgresTheory]
    [InlineData(ConnectedAccountProviders.Graph)]
    [InlineData(ConnectedAccountProviders.Google)]
    public async Task ReconnectOnlyUpdatesMatchingIdentityAndClearsThatConnectionsPreviews(string provider)
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (first, _) = await test.ConnectAsync(test.OwnerId, provider, "first", cleanup: true);
        var (second, _) = await test.ConnectAsync(test.OwnerId, provider, "second", cleanup: true);
        var (bobs, _) = await test.ConnectAsync(test.OtherOwnerId, provider, "first", cleanup: true);
        var accounts = test.Alice.GetRequiredService<AccountConnections>();
        var bobAccounts = test.Bob.GetRequiredService<AccountConnections>();
        Assert.Null(await bobAccounts.GetGrantAsync(first, default));
        Assert.Null(await bobAccounts.GetReconnectTargetAsync(provider, first, default));
        Assert.Null(await bobAccounts.RemoveAsync(first, default));

        var preview = await PrepareAsync(test, test.OwnerId, first);
        var secondPreview = await PrepareAsync(test, test.OwnerId, second);
        var bobsPreview = await PrepareAsync(test, test.OtherOwnerId, bobs);
        var target = Assert.IsType<ReconnectTarget>(await accounts.GetReconnectTargetAsync(provider, first, default));
        Assert.Equal("account-mismatch", await accounts.SaveAsync(provider, target, new ProviderAccount("second", "first@example.test"),
            Tokens("updated"), default, access: ConnectedAccountAccess.MailRead));
        Assert.Equal("synthetic-refresh", (await accounts.GetGrantAsync(first, default))!.Tokens.RefreshToken);
        await AssertPreviewAsync(test, test.OwnerId, preview, exists: true);

        Assert.Equal("reconnected", await accounts.SaveAsync(provider, target, new ProviderAccount("first", "first@example.test"),
            Tokens("updated"), default, access: ConnectedAccountAccess.MailRead));
        Assert.Equal("connection-changed", await accounts.SaveAsync(provider, target, new ProviderAccount("first", "first@example.test"),
            Tokens("stale"), default, access: ConnectedAccountAccess.MailRead));
        Assert.Equal("updated", (await accounts.GetGrantAsync(first, default))!.Tokens.RefreshToken);
        await AssertPreviewAsync(test, test.OwnerId, preview, exists: false);
        await AssertPreviewAsync(test, test.OwnerId, secondPreview, exists: true);
        await AssertPreviewAsync(test, test.OtherOwnerId, bobsPreview, exists: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(new TabWorkRequest("stale-preview", "mail",
            "Apply cleanup", Kind: MailJobKinds.ApplyCleanupPlan, ConnectionAlias: first, PreviewJobId: preview.Plan.Id,
            ConfirmationDigest: preview.Plan.Digest)));

        var current = await accounts.GetReconnectTargetAsync(provider, first, default);
        Assert.Equal("reconnected", await accounts.SaveAsync(provider, current, new ProviderAccount("first", "first@example.test"),
            Tokens("restored"), default, ConnectedAccountAccess.MailRead | ConnectedAccountAccess.MailWrite));
        var toRemove = await PrepareAsync(test, test.OwnerId, first);
        Assert.Equal(provider, await accounts.RemoveAsync(first, default));
        Assert.Null(await test.Alice.GetRequiredService<ITayOsUser>().ReadAccountAsync(first, default));
        await AssertPreviewAsync(test, test.OwnerId, toRemove, exists: false);
        await AssertPreviewAsync(test, test.OwnerId, secondPreview, exists: true);
        await AssertPreviewAsync(test, test.OtherOwnerId, bobsPreview, exists: true);

        static DelegatedTokens Tokens(string refresh) =>
            new("synthetic-access", refresh, DateTimeOffset.UtcNow.AddHours(1), InboxDatabaseTest.GoogleClientId);
    }

    [PostgresFact]
    public async Task PreviewBoundToAnEarlierConnectionRevisionCannotBeConfirmed()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var operations = test.Alice.GetRequiredService<ITayOsUser>().Mail.Operations;
        var stale = Read(await operations.PrepareReviewAsync(alias, "Inbox", 1), "operationId");

        // Simulate reconnect cleanup missing a prepared operation, so only the revision check can reject it.
        await using (var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(test.OwnerId))
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE google.accounts SET "Revision" = {Guid.NewGuid()}
                WHERE "OwnerId" = {test.OwnerId} AND "Alias" = {alias}
                """);
        }
        var current = Read(await operations.PrepareReviewAsync(alias, "Inbox", 1), "operationId");

        Assert.Equal("stale-connection", Read(await operations.ConfirmReviewAsync(stale, alias, dryRun: false), "status"));
        Assert.Equal("not-found", Read(await operations.ConfirmReviewAsync(stale, alias, dryRun: false), "status"));
        Assert.Equal("confirmed", Read(await operations.ConfirmReviewAsync(current, alias, dryRun: false), "status"));
    }

    private static readonly InboxMessage[] StandardInbox =
    [
        InboxDatabaseTest.Message("n1", "Re: Weekly digest 12") with { Sender = "News <news@example.test>" },
        InboxDatabaseTest.Message("n2", "Weekly digest 13") with { Sender = "News <NEWS@example.test>" },
        InboxDatabaseTest.Message("p1", "Sale ends today"),
        InboxDatabaseTest.Message("r1", "Can you review this?") with { Sender = "News <news@example.test>" },
        InboxDatabaseTest.Message("h1", "Old newsletter"),
        InboxDatabaseTest.Message("k1", "Family photos")
    ];

    /// <summary>
    /// Two newsletter issues that share a sender and normalized subject, a promotion, and three messages cleanup must
    /// leave alone: one that needs the owner, one already handled and one from a sender the owner keeps.
    /// </summary>
    internal static async Task SeedStandardAsync(InboxDatabaseTest test, Guid owner, string alias,
        params (InboxMessage Message, MailSuggestion Suggestion)[] extra)
    {
        await test.SeedAsync(owner, alias, [.. StandardInbox, .. extra.Select(e => e.Message)]);
        await test.ClassifyAsync(owner, alias, [("n1", MailCategory.None, MailSuggestion.Archive),
            ("n2", MailCategory.None, MailSuggestion.Archive), ("p1", MailCategory.None, MailSuggestion.Delete),
            ("r1", MailCategory.Reply, MailSuggestion.Archive), ("h1", MailCategory.None, MailSuggestion.Archive),
            ("k1", MailCategory.None, MailSuggestion.Delete), .. extra.Select(e => (e.Message.Id, MailCategory.None, e.Suggestion))]);
        var scope = test.For(owner);
        Assert.True(await scope.GetRequiredService<ITayOsUser>().Mail.Inbox.SetHandledAsync(alias, "h1", true, default));
        Assert.True(await scope.GetRequiredService<ITayOsUser>().Mail.CleanupPlans.KeepSenderAsync(alias, "k1", default));
    }

    internal static ICleanupPlans Plans(InboxDatabaseTest test) => test.Alice.GetRequiredService<ITayOsUser>().Mail.CleanupPlans;

    /// <summary>Queues and runs a cleanup preview for the owner's mailbox and returns the saved plan.</summary>
    internal static async Task<CleanupPlanView> PreviewAsync(InboxDatabaseTest test, string alias, Guid? owner = null)
    {
        var scope = test.For(owner ?? test.OwnerId);
        var job = await scope.GetRequiredService<ITayOsUser>().Jobs.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"),
            "mail", "Prepare cleanup preview", Kind: MailJobKinds.BuildCleanupPreview, ConnectionAlias: alias));
        await test.RunAsync(Guid.Parse(job.Id));
        return Assert.IsType<CleanupPlanView>(await scope.GetRequiredService<ITayOsUser>().Mail.CleanupPlans.GetAsync(Guid.Parse(job.Id), default));
    }

    internal static TabWorkRequest Apply(string alias, CleanupPlanView plan, string digest) =>
        new($"apply:{plan.Id:N}", "mail", "Apply cleanup", Kind: MailJobKinds.ApplyCleanupPlan, ConnectionAlias: alias,
            PreviewJobId: plan.Id, ConfirmationDigest: digest);

    /// <summary>Confirms Alice's plan with <paramref name="digest"/> and runs the apply job.</summary>
    internal static async Task<JobOutcome> RunApplyAsync(InboxDatabaseTest test, string alias, CleanupPlanView plan, string digest)
    {
        var job = await test.Orchestrator.QueueAsync(Apply(alias, plan, digest));
        return await test.RunAsync(Guid.Parse(job.Id));
    }

    /// <summary>Runs the semantic index job that the owner's last sync queued.</summary>
    internal static async Task EmbedAsync(InboxDatabaseTest test, Guid owner)
    {
        var jobs = await test.For(owner).GetRequiredService<ITayOsUser>().Jobs.GetAllAsync();
        var queued = Assert.Single(jobs, job => job.Kind == MailJobKinds.EmbedMessages && job.Status == WorkItemStatus.Queued);
        await test.RunAsync(Guid.Parse(queued.Id));
    }

    internal static async Task<IReadOnlyList<InboxMessageView>> GroupAsync(InboxDatabaseTest test, string alias, InboxGroup group) =>
        (await test.Inbox.GetOverviewAsync(new InboxQuery(Mailbox: alias), default)).Group(group).Messages;

    private static async Task<List<string>> AllMessagesAsync(InboxDatabaseTest test, string alias) =>
        [.. (await test.Inbox.GetOverviewAsync(new InboxQuery(Mailbox: alias), default)).Groups.SelectMany(g => g.Messages).Select(m => m.MessageId)];

    internal static async Task<string> ReconnectAsync(InboxDatabaseTest test, string provider, string alias, string subject)
    {
        var accounts = test.Alice.GetRequiredService<AccountConnections>();
        var target = await accounts.GetReconnectTargetAsync(provider, alias, default);
        return await accounts.SaveAsync(provider, target, new ProviderAccount(subject, $"{subject}@example.test"),
            new DelegatedTokens($"synthetic-access-{subject}", "synthetic-refresh", DateTimeOffset.UtcNow.AddHours(1),
                InboxDatabaseTest.GoogleClientId), default, access: ConnectedAccountAccess.MailRead);
    }

    /// <summary>A completed cleanup preview and a prepared mailbox operation on one connection.</summary>
    private static async Task<(CleanupPlanView Plan, string Prepared)> PrepareAsync(InboxDatabaseTest test, Guid owner, string alias)
    {
        var plan = await PreviewAsync(test, alias, owner);
        var prepared = Read(await test.For(owner).GetRequiredService<ITayOsUser>().Mail.Operations.PrepareReviewAsync(alias, "Inbox", 1),
            "operationId");
        return (plan, prepared);
    }

    private static async Task AssertPreviewAsync(InboxDatabaseTest test, Guid owner, (CleanupPlanView Plan, string Prepared) preview,
        bool exists)
    {
        var scope = test.For(owner);
        Assert.Equal(exists, await scope.GetRequiredService<ITayOsUser>().Jobs.GetByIdAsync(preview.Plan.Id.ToString()) is not null);
        var status = Read(await scope.GetRequiredService<ITayOsUser>().Mail.Operations.ConfirmReviewAsync(preview.Prepared,
            preview.Plan.MailboxAlias, dryRun: true), "status");
        Assert.Equal(exists ? "confirmed-dry-run" : "not-found", status);
    }

    private static string Read(string json, string property) =>
        System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty(property).GetString()!;

    internal static float[] Axis(int axis)
    {
        var vector = new float[axis + 1];
        vector[axis] = 1;
        return vector;
    }

    /// <summary>Newsletters and bulletins mean nearly the same; promotions and everything else mean something else.</summary>
    internal static KeywordEmbeddings Newsletters() =>
        new(("digest", Axis(0)), ("bulletin", [0.98f, 0.1f]), ("Sale", Axis(1)));
}

/// <summary>
/// Embeds text by the first keyword it contains, in the indexed 1536-dimension size. Text without a keyword gets an
/// axis of its own, so it is unlike everything else.
/// </summary>
internal sealed class KeywordEmbeddings(params (string Keyword, float[] Vector)[] keywords) : IEmbeddingGenerator<string, Embedding<float>>
{
    private const int Dimensions = 1536;
    private readonly EmbeddingGeneratorMetadata _metadata = new("synthetic", null, "synthetic-embeddings", Dimensions);
    private readonly Dictionary<string, int> _axes = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(value =>
        {
            var vector = new float[Dimensions];
            if (keywords.FirstOrDefault(k => value.Contains(k.Keyword, StringComparison.OrdinalIgnoreCase)) is { Vector: { } match })
            {
                match.CopyTo(vector, 0);
            }
            else
            {
                lock (_gate)
                {
                    if (!_axes.TryGetValue(value, out var axis))
                    {
                        axis = 100 + _axes.Count;
                        _axes[value] = axis;
                    }
                    vector[axis] = 1;
                }
            }
            return new Embedding<float>(vector);
        })));

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata : null;

    public void Dispose()
    {
    }
}
