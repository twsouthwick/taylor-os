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
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = MailFolderSyncScenarioTests.FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        var selection = test.Alice.Mail.FolderSelection;
        var watched = (await selection.SetWatchedAsync(alias, "receipts", true, default),
            await selection.SetWatchedAsync(alias, "archive", true, default));
        folders.Add("receipts", InboxDatabaseTest.Message("keep", "Old receipt"),
            InboxDatabaseTest.Message("stale", "Stale receipt"), InboxDatabaseTest.Message("moved", "Moved receipt"));
        await test.SyncAsync(test.OwnerId, alias);
        await test.ClassifyAsync(test.OwnerId, alias, ("keep", MailCategory.None, action),
            ("stale", MailCategory.None, action), ("moved", MailCategory.None, action));
        var plan = await PreviewAsync(test, alias);
        var movesBeforeApply = test.Provider.FolderMoveRequests.Count;
        // One move is detected by sync. The other is only detected at the provider after the plan is approved.
        folders.Move("receipts", "archive", "moved");
        folders.Add("archive", InboxDatabaseTest.Message("keep", "Old receipt"));
        await test.SyncAsync(test.OwnerId, alias);
        var before = (await test.Inbox.GetOverviewAsync(new(), default)).Messages.Single(m => m.MessageId == "keep");
        folders.Remove("receipts", "stale");
        var moves = new List<(string Source, string Destination)>();
        test.Provider.MoveFromFolder = (id, source, destination) =>
        {
            moves.Add((source, destination));
            if (id != "keep") return CleanupWriteResult.NotInExpectedFolder;
            folders.Remove(source, id);
            return CleanupWriteResult.Moved;
        };

        // Act
        var outcome = await RunApplyAsync(test, alias, plan, plan.Digest);

        // Assert
        Assert.Equal((MailFolderWatchResult.Saved, MailFolderWatchResult.Saved), watched);
        Assert.Equal(3, plan.Included);
        Assert.All(plan.Groups, g => Assert.Equal(("Receipts", folderLabel), (g.SourceFolderName, g.FolderDestinationLabel)));
        Assert.Equal(0, movesBeforeApply);
        Assert.Equal("Receipts", before.FolderName);
        Assert.Contains("Moved 1, skipped 2, failed 0", outcome.Message);
        Assert.Equal(["keep", "stale"], test.Provider.FolderMoveRequests.Select(w => w.MessageId).Order());
        Assert.All(moves, move => Assert.Equal(("receipts", expectedDestination), move));
        Assert.Empty(test.Provider.AttemptedWrites);
        var browsing = test.Alice.Mail.Folders;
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

    [PostgresTheory]
    [InlineData("another digest")]
    [InlineData("another owner")]
    [InlineData("the digest from before a group was skipped")]
    public async Task OnlyTheOwnersCurrentDigestCanConfirmAPreview(string confirmation)
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plan = await PreviewAsync(test, alias);
        var jobs = confirmation == "another owner" ? test.Bob.Jobs : test.Orchestrator;
        var digest = confirmation == "another digest" ? "not-the-digest" : plan.Digest;
        if (confirmation == "the digest from before a group was skipped")
            // Skipping a group changes what would move, so the earlier digest no longer confirms it.
            await Plans(test).ExcludeGroupAsync(plan.Id, plan.Groups.Single(g => g.DestinationId == GmailCleanupDestination.Trash).Key,
                false, default);

        // Act
        var error = await Record.ExceptionAsync(() => jobs.QueueAsync(Apply(alias, plan, digest)));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.NotEqual(CleanupPlanStatus.Confirmed, (await Plans(test).GetLatestAsync(alias, default))!.Status);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task APreviewIsConfirmedOnceAndAFinishedApplyIsReturnedRatherThanQueuedAgain()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plans = Plans(test);
        var plan = await PreviewAsync(test, alias);
        var promo = plan.Groups.Single(g => g.DestinationId == GmailCleanupDestination.Trash);
        var changed = Assert.IsType<CleanupPlanView>(await plans.ExcludeGroupAsync(plan.Id, promo.Key, false, default));

        // Act
        var bobEdit = await test.Bob.Mail.CleanupPlans.ExcludeGroupAsync(plan.Id, plan.Groups[0].Key, false, default);
        var jobs = await Task.WhenAll(test.Orchestrator.QueueAsync(Apply(alias, plan, changed.Digest)),
            test.Orchestrator.QueueAsync(Apply(alias, plan, changed.Digest)));
        var confirmed = Assert.IsType<CleanupPlanView>(await plans.GetLatestAsync(alias, default));
        // A confirmed plan can no longer be edited.
        var editAfterConfirm = await plans.ExcludeGroupAsync(plan.Id, confirmed.Groups[0].Key, false, default);
        // The apply job ends without applying anything; confirming again returns it rather than queueing another.
        var job = await test.ClaimAsync(Guid.Parse(jobs[0].Id));
        var finished = await test.System.GetRequiredService<IJobLeaseStore>().FinishAsync(job, WorkItemStatus.Completed, "Done.", null,
            new JobResult([], [], 1, 0), TimeSpan.Zero, default);
        var replay = await test.Orchestrator.QueueAsync(Apply(alias, plan, changed.Digest));
        var staleReplay = await Record.ExceptionAsync(() => test.Orchestrator.QueueAsync(Apply(alias, plan, plan.Digest)));

        // Assert
        Assert.NotEqual(plan.Digest, changed.Digest);
        Assert.Null(bobEdit);
        Assert.Equal(jobs[0].Id, jobs[1].Id);
        Assert.Equal((MailJobKinds.ApplyCleanupPlan, alias), (jobs[0].Kind, jobs[0].ConnectionAlias));
        Assert.Equal(CleanupPlanStatus.Confirmed, confirmed.Status);
        Assert.Null(editAfterConfirm);
        Assert.True(finished);
        Assert.Equal((jobs[0].Id, WorkItemStatus.Completed), (replay.Id, replay.Status));
        Assert.IsType<InvalidOperationException>(staleReplay);
        Assert.DoesNotContain(await test.Orchestrator.GetAllAsync(), j => j.Status == WorkItemStatus.Queued);
        // The plan is finalized rather than shown as still running, and nothing moved.
        var orphaned = Assert.IsType<CleanupPlanView>(await plans.GetLatestAsync(alias, default));
        Assert.Equal(CleanupPlanStatus.Applied, orphaned.Status);
        Assert.All(orphaned.Groups.Where(g => !g.Excluded), g => Assert.Equal((0, g.Count), (g.Moved, g.Skipped)));
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExpiredOrSupersededPreviewCannotBeConfirmed(bool expired)
    {
        // Arrange
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services => services.AddSingleton<TimeProvider>(clock));
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var first = await PreviewAsync(test, alias);
        var second = await PreviewAsync(test, alias);
        if (expired)
            clock.Advance(second.ExpiresAtUtc - second.CreatedAtUtc);
        var confirmed = expired ? second : first;

        // Act
        var error = await Record.ExceptionAsync(() => test.Orchestrator.QueueAsync(Apply(alias, confirmed, confirmed.Digest)));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        if (expired)
            Assert.Equal(CleanupPlanStatus.Expired, (await Plans(test).GetLatestAsync(alias, default))!.Status);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task ReconnectingExpiresTheConfirmedPlanBeforeAnythingMoves()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        var plan = await PreviewAsync(test, alias);
        var apply = await test.Orchestrator.QueueAsync(Apply(alias, plan, plan.Digest));

        // Act
        var status = await ReconnectAsync(test, ConnectedAccountProviders.Google, alias, "alice");
        var confirmAgain = await Record.ExceptionAsync(() => test.Orchestrator.QueueAsync(Apply(alias, plan, plan.Digest)));

        // Assert
        Assert.Equal("reconnected", status);
        Assert.Equal(CleanupPlanStatus.Expired, (await Plans(test).GetLatestAsync(alias, default))!.Status);
        Assert.Null(await test.Orchestrator.GetByIdAsync(apply.Id));
        Assert.Equal(MailAccountAccess.Read, (await test.Alice.AccountConnections()
            .GetGrantAsync(alias, default))!.Access);
        Assert.IsType<InvalidOperationException>(confirmAgain);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresTheory]
    [InlineData("suggested", 2)]
    [InlineData("needs you", 1)]
    [InlineData("handled", 1)]
    [InlineData("handled after the preview read it", 1)]
    [InlineData("kept", 0)]
    [InlineData("kept in another mailbox", 2)]
    [InlineData("kept by another owner", 2)]
    [InlineData("skipped in two previews", 0)]
    [InlineData("two groups skipped in one preview", 2)]
    [InlineData("kept, then forgotten", 2)]
    [InlineData("kept, then reset", 2)]
    public async Task APreviewLeavesOutMailThatNeedsTheOwnerIsHandledOrComesFromASenderKeptInThatMailbox(string state,
        int newsletters)
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        var (other, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias,
            (InboxDatabaseTest.Message("n3", "Event invite") with { Sender = "News <news@example.test>" }, MailSuggestion.Delete));
        await SeedStandardAsync(test, test.OwnerId, other);
        var plans = Plans(test);
        var handledLate = false;
        var setup = new List<object>();
        switch (state)
        {
            case "handled after the preview read it":
                // The save rereads every planned message under the owner lock, after the candidates were read.
                test.Faults.ArmBefore(sql => sql.Contains("inbox_messages", StringComparison.Ordinal)
                    && sql.Contains("count(*)", StringComparison.OrdinalIgnoreCase), () =>
                {
                    test.Faults.ArmBefore(sql => sql.Contains("FROM owners", StringComparison.Ordinal)
                        && sql.Contains("FOR UPDATE", StringComparison.Ordinal), async () =>
                        handledLate = await test.Inbox.SetHandledAsync(alias, "n1", true, default));
                    return Task.CompletedTask;
                });
                break;
            case "needs you":
                await test.ClassifyAsync(test.OwnerId, alias, ("n1", MailCategory.Reply, MailSuggestion.Archive));
                break;
            case "handled":
                setup.Add(await test.Inbox.SetHandledAsync(alias, "n1", true, default));
                break;
            case "kept":
                setup.Add(await plans.KeepSenderAsync(alias, "n1", default));
                break;
            case "kept in another mailbox":
                setup.Add(await plans.KeepSenderAsync(other, "n1", default));
                break;
            case "kept by another owner":
                setup.Add(await test.Bob.Mail.CleanupPlans.KeepSenderAsync(alias, "n1", default));
                break;
            case "skipped in two previews":
                for (var review = 0; review < 2; review++)
                {
                    var skipped = await PreviewAsync(test, alias);
                    await plans.ExcludeGroupAsync(skipped.Id, NewsGroup(skipped).Key, false, default);
                }
                break;
            case "two groups skipped in one preview":
                var plan = await PreviewAsync(test, alias);
                foreach (var group in plan.Groups.Where(g => g.Sender.Contains("news@", StringComparison.OrdinalIgnoreCase)).ToList())
                    await plans.ExcludeGroupAsync(plan.Id, group.Key, false, default);
                break;
            case "kept, then forgotten":
                setup.Add(await plans.KeepSenderAsync(alias, "n1", default));
                setup.Add(await plans.ForgetSenderAsync(alias, "news@example.test", default));
                break;
            case "kept, then reset":
                setup.Add(await plans.KeepSenderAsync(alias, "n1", default));
                setup.Add(await plans.ResetPreferencesAsync(alias, default));
                break;
        }

        // Act
        var preview = await PreviewAsync(test, alias);

        // Assert
        Assert.Equal(newsletters, preview.Groups.Where(g => g.DestinationId == GmailCleanupDestination.Archive
            && g.Sender.Contains("news@", StringComparison.OrdinalIgnoreCase)).Sum(g => g.Count));
        Assert.DoesNotContain(preview.Groups, g => g.Subject is "Can you review this?" or "Old newsletter");
        object[] expectedSetup = state switch
        {
            "handled" or "kept" or "kept in another mailbox" => [true],
            "kept by another owner" => [false],
            "kept, then forgotten" => [true, true],
            "kept, then reset" => [true, 2],
            _ => []
        };
        Assert.Equal(expectedSetup, setup);
        Assert.Equal(state == "handled after the preview read it", handledLate);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresTheory]
    [InlineData("no sender kept", 3)]
    [InlineData("kept", 0)]
    [InlineData("skipped in two previews", 0)]
    [InlineData("kept in another mailbox", 3)]
    [InlineData("kept, then forgotten", 3)]
    public async Task MailCloseInMeaningToAKeptSendersMailIsLeftOutOnlyInThatMailbox(string state, int archived)
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services =>
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(Newsletters()));
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        var (other, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias);
        await EmbedAsync(test, test.OwnerId);
        await SeedStandardAsync(test, test.OwnerId, other);
        await EmbedAsync(test, test.OwnerId);
        var plans = Plans(test);
        var setup = new List<bool>();
        switch (state)
        {
            case "kept":
                setup.Add(await plans.KeepSenderAsync(alias, "n1", default));
                break;
            case "skipped in two previews":
                for (var review = 0; review < 2; review++)
                {
                    var skipped = await PreviewAsync(test, alias);
                    await plans.ExcludeGroupAsync(skipped.Id, NewsGroup(skipped).Key, false, default);
                }
                break;
            case "kept in another mailbox":
                setup.Add(await plans.KeepSenderAsync(other, "n1", default));
                break;
            case "kept, then forgotten":
                setup.Add(await plans.KeepSenderAsync(alias, "n1", default));
                setup.Add(await plans.ForgetSenderAsync(alias, "news@example.test", default));
                break;
        }
        // A bulletin from another sender arrives that means nearly the same as the newsletter.
        test.Provider.Deliver(mailbox, InboxDatabaseTest.Message("b1", "Your bulletin"));
        await test.SyncAsync(test.OwnerId, alias);
        await test.ClassifyAsync(test.OwnerId, alias, ("b1", MailCategory.None, MailSuggestion.Archive));
        await EmbedAsync(test, test.OwnerId);

        // Act
        var preview = await PreviewAsync(test, alias);

        // Assert
        Assert.Equal(archived, preview.Groups.Where(g => g.DestinationId == GmailCleanupDestination.Archive).Sum(g => g.Count));
        Assert.All(setup, ok => Assert.True(ok));
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresTheory]
    [InlineData("newsletter group kept from the preview", 2, 0, true, 1)]
    [InlineData("newsletter sender kept while the preview is open", 1, 0, true, 1)]
    [InlineData("mail handled while the run is under way", 1, 5, false, 0)]
    public async Task AnOpenPreviewOrRunningCleanupLeavesOutMailThatStopsQualifying(string state, int writes, int skipped,
        bool newsKept, int bulletinDeclines)
    {
        // Arrange
        // n2 isn't similar to n1, so b1 joins n1's group while the exact group stays the anchor.
        var embeddings = new KeywordEmbeddings(("digest 12", Axis(0)), ("bulletin", [0.98f, 0.1f]), ("Sale", Axis(1)));
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services =>
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings));
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        await SeedStandardAsync(test, test.OwnerId, alias, (InboxDatabaseTest.Message("b1", "Your bulletin"), MailSuggestion.Archive),
            (InboxDatabaseTest.Message("b2", "Unrelated news") with { Sender = "Sender b1 <b1@example.test>" }, MailSuggestion.Delete),
            (InboxDatabaseTest.Message("n3", "Event invite") with { Sender = "News <news@example.test>" }, MailSuggestion.Delete));
        await EmbedAsync(test, test.OwnerId);
        var plans = Plans(test);
        var plan = await PreviewAsync(test, alias);
        var news = NewsGroup(plan);
        var digest = plan.Digest;
        CleanupPlanView? edited = null;
        var setup = new List<bool>();
        switch (state)
        {
            case "newsletter group kept from the preview":
                // Always keep on a group keeps only the sender it shows and drops that sender's other groups too.
                edited = await plans.ExcludeGroupAsync(plan.Id, news.Key, true, default);
                digest = edited!.Digest;
                break;
            case "newsletter sender kept while the preview is open":
                // Keeping the newsletter protects b1 as its neighbour; that isn't the owner skipping b1's sender.
                setup.Add(await plans.KeepSenderAsync(alias, "n1", default));
                var b2 = plan.Groups.Single(g => g.Subject == "Unrelated news");
                edited = await plans.ExcludeGroupAsync(plan.Id, b2.Key, false, default);
                digest = edited!.Digest;
                break;
            case "mail handled while the run is under way":
                // Each write rechecks its message: mail handled after the first write starts is skipped.
                var handled = false;
                test.Provider.BeforeMove = async (messageId, ct) =>
                {
                    if (handled) return;
                    handled = true;
                    foreach (var id in new[] { "n1", "n2", "n3", "b1", "b2", "p1" }.Where(id => id != messageId))
                        setup.Add(await test.Inbox.SetHandledAsync(alias, id, true, ct));
                };
                break;
        }

        // Act
        await RunApplyAsync(test, alias, plan, digest);

        // Assert
        Assert.Equal(6, plan.Included);
        Assert.Equal(3, news.Count);
        Assert.All(setup, ok => Assert.True(ok));
        if (newsKept)
            Assert.IsType<CleanupPlanView>(edited);
        if (state == "newsletter group kept from the preview")
            Assert.All(edited!.Groups.Where(g => g.Sender.Contains("news@", StringComparison.OrdinalIgnoreCase)),
                g => Assert.True(g.Excluded));
        Assert.Equal(writes, test.Provider.AttemptedWrites.Count);
        var finished = (await plans.GetAsync(plan.Id, default))!.Groups;
        Assert.Equal((writes, skipped), (finished.Sum(g => g.Moved), finished.Sum(g => g.Skipped)));
        // A kept sender's groups, including the neighbour that joined by meaning, are dropped from the open preview.
        Assert.All(finished.Where(g => g.Sender.Contains("news@", StringComparison.OrdinalIgnoreCase)),
            g => Assert.Equal(newsKept, g.Excluded));
        if (newsKept)
            Assert.DoesNotContain(test.Provider.AttemptedWrites, w => w.MessageId is "n1" or "n2" or "n3" or "b1");
        var preferences = await plans.ListPreferencesAsync(alias, default);
        Assert.Equal(newsKept, preferences.SingleOrDefault(p => p.SenderKey == "news@example.test")?.KeepAlways ?? false);
        var bulletin = preferences.SingleOrDefault(p => p.SenderKey == "b1@example.test");
        Assert.Equal((false, bulletinDeclines), (bulletin?.KeepAlways ?? false, bulletin?.Declined ?? 0));
    }

    [PostgresTheory]
    [InlineData("for every mailbox", "Saved", true)]
    [InlineData("for this mailbox", "Saved", true)]
    [InlineData("for another mailbox", "Saved", false)]
    [InlineData("by another owner for their mailbox", "Saved", false)]
    [InlineData("by another owner for this mailbox", "MailboxNotFound", false)]
    [InlineData("then deleted by another owner", "False", true)]
    [InlineData("with a blank name", "Invalid", false)]
    [InlineData("past the limit", "LimitReached", false)]
    [InlineData("then the mailbox was disconnected", "google", false)]
    public async Task AMailboxListsOnlyItsOwnersValidInstructionsForItOrForEveryMailbox(string saved, string result, bool listed)
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        var (other, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook", cleanup: true);
        var (bobs, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "bob", cleanup: true);
        var store = test.Alice.Mail.CleanupInstructions;
        var bob = test.Bob.Mail.CleanupInstructions;
        const string text = "Archive newsletters\u0007after a week.";
        CleanupInstructionView? instruction = null;
        var setup = new List<CleanupInstructionSaveResult>();
        if (saved is "then deleted by another owner" or "then the mailbox was disconnected")
        {
            var (setupResult, setupInstruction) = await store.SaveAsync(alias, "News", text, default);
            setup.Add(setupResult);
            instruction = setupInstruction;
        }
        if (saved == "past the limit")
        {
            for (var i = 0; i < 20; i++)
                setup.Add((await store.SaveAsync(alias, $"Rule {i}", $"Rule {i}.", default)).Result);
        }

        // Act
        var outcome = saved switch
        {
            "for every mailbox" => (await store.SaveAsync(null, "News", text, default)).Result.ToString(),
            "for another mailbox" => (await store.SaveAsync(other, "News", text, default)).Result.ToString(),
            "by another owner for their mailbox" => (await bob.SaveAsync(bobs, "News", text, default)).Result.ToString(),
            "by another owner for this mailbox" => (await bob.SaveAsync(alias, "News", text, default)).Result.ToString(),
            "then deleted by another owner" => (await bob.DeleteAsync(instruction!.Id, default)).ToString(),
            "with a blank name" => (await store.SaveAsync(alias, "  ", text, default)).Result.ToString(),
            "then the mailbox was disconnected" => await test.Alice.AccountConnections().RemoveAsync(alias, default),
            _ => (await store.SaveAsync(alias, "News", text, default)).Result.ToString()
        };
        var instructions = await store.ListAsync(alias, default);

        // Assert
        Assert.All(setup, r => Assert.Equal(CleanupInstructionSaveResult.Saved, r));
        Assert.Equal(result, outcome);
        Assert.Equal(listed, instructions.Any(i => i.Text == "Archive newsletters after a week."));
        Assert.DoesNotContain(instructions, i => i.Text.Contains('\u0007', StringComparison.Ordinal));
    }

    [PostgresTheory]
    [InlineData(ConnectedAccountProviders.Graph)]
    [InlineData(ConnectedAccountProviders.Google)]
    public async Task ReconnectOnlyUpdatesMatchingIdentityAndClearsThatConnectionsPreviews(string provider)
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (first, _) = await test.ConnectAsync(test.OwnerId, provider, "first", cleanup: true);
        var (second, _) = await test.ConnectAsync(test.OwnerId, provider, "second", cleanup: true);
        var (bobs, _) = await test.ConnectAsync(test.OtherOwnerId, provider, "first", cleanup: true);
        var accounts = test.Alice.AccountConnections();
        var bobAccounts = test.Bob.AccountConnections();
        var preview = await PrepareAsync(test, test.OwnerId, first);
        var secondPreview = await PrepareAsync(test, test.OwnerId, second);
        var bobsPreview = await PrepareAsync(test, test.OtherOwnerId, bobs);
        var target = Assert.IsType<ReconnectTarget>(await accounts.GetReconnectTargetAsync(provider, first, default));
        var matching = new ProviderAccount("first", "first@example.test");

        // Act
        var bobGrant = await bobAccounts.GetGrantAsync(first, default);
        var bobTarget = await bobAccounts.GetReconnectTargetAsync(provider, first, default);
        var bobRemove = await bobAccounts.RemoveAsync(first, default);
        var mismatch = await accounts.SaveAsync(provider, target, new ProviderAccount("second", "first@example.test"),
            Tokens("updated"), default, access: MailAccountAccess.Read);
        var refreshAfterMismatch = (await accounts.GetGrantAsync(first, default))!.Tokens.RefreshToken;
        var previewAfterMismatch = await PreviewStateAsync(test, test.OwnerId, preview);
        var reconnected = await accounts.SaveAsync(provider, target, matching, Tokens("updated"), default,
            access: MailAccountAccess.Read);
        var staleTarget = await accounts.SaveAsync(provider, target, matching, Tokens("stale"), default,
            access: MailAccountAccess.Read);
        var refreshAfterReconnect = (await accounts.GetGrantAsync(first, default))!.Tokens.RefreshToken;
        var previewsAfterReconnect = (await PreviewStateAsync(test, test.OwnerId, preview),
            await PreviewStateAsync(test, test.OwnerId, secondPreview), await PreviewStateAsync(test, test.OtherOwnerId, bobsPreview));
        var staleApply = await Record.ExceptionAsync(() => test.Orchestrator.QueueAsync(new TabWorkRequest("stale-preview", "mail",
            "Apply cleanup", Kind: MailJobKinds.ApplyCleanupPlan, ConnectionAlias: first, PreviewJobId: preview.Plan.Id,
            ConfirmationDigest: preview.Plan.Digest)));
        var current = await accounts.GetReconnectTargetAsync(provider, first, default);
        var restored = await accounts.SaveAsync(provider, current, matching, Tokens("restored"), default,
            MailAccountAccess.Read | MailAccountAccess.Write);
        var toRemove = await PrepareAsync(test, test.OwnerId, first);
        var removed = await accounts.RemoveAsync(first, default);

        // Assert
        Assert.Equal((null, null, null), (bobGrant, bobTarget, bobRemove));
        Assert.Equal(("account-mismatch", "synthetic-refresh", true), (mismatch, refreshAfterMismatch, previewAfterMismatch));
        Assert.Equal(("reconnected", "connection-changed", "updated"), (reconnected, staleTarget, refreshAfterReconnect));
        Assert.Equal((false, true, true), previewsAfterReconnect);
        Assert.IsType<InvalidOperationException>(staleApply);
        Assert.Equal(("reconnected", provider), (restored, removed));
        Assert.Null(await test.Alice.ReadAccountAsync(first, default));
        Assert.False(await PreviewStateAsync(test, test.OwnerId, toRemove));
        Assert.True(await PreviewStateAsync(test, test.OwnerId, secondPreview));
        Assert.True(await PreviewStateAsync(test, test.OtherOwnerId, bobsPreview));

        static DelegatedTokens Tokens(string refresh) =>
            new("synthetic-access", refresh, DateTimeOffset.UtcNow.AddHours(1), InboxDatabaseTest.GoogleClientId);
    }

    [PostgresFact]
    public async Task PreviewBoundToAnEarlierConnectionRevisionCannotBeConfirmed()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var operations = test.Alice.Mail.Operations;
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

        // Act
        var status = Read(await operations.ConfirmReviewAsync(stale, alias, dryRun: false), "status");
        var again = Read(await operations.ConfirmReviewAsync(stale, alias, dryRun: false), "status");
        var currentStatus = Read(await operations.ConfirmReviewAsync(current, alias, dryRun: false), "status");

        // Assert
        Assert.Equal(("stale-connection", "not-found", "confirmed"), (status, again, currentStatus));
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
        Assert.True(await scope.Mail.Inbox.SetHandledAsync(alias, "h1", true, default));
        Assert.True(await scope.Mail.CleanupPlans.KeepSenderAsync(alias, "k1", default));
    }

    internal static ICleanupPlans Plans(InboxDatabaseTest test) => test.Alice.Mail.CleanupPlans;

    /// <summary>Queues and runs a cleanup preview for the owner's mailbox and returns the saved plan.</summary>
    internal static async Task<CleanupPlanView> PreviewAsync(InboxDatabaseTest test, string alias, Guid? owner = null)
    {
        var scope = test.For(owner ?? test.OwnerId);
        var job = await scope.Jobs.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"),
            "mail", "Prepare cleanup preview", Kind: MailJobKinds.BuildCleanupPreview, ConnectionAlias: alias));
        await test.RunAsync(Guid.Parse(job.Id));
        return Assert.IsType<CleanupPlanView>(await scope.Mail.CleanupPlans.GetAsync(Guid.Parse(job.Id), default));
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
        var jobs = await test.For(owner).Jobs.GetAllAsync();
        var queued = Assert.Single(jobs, job => job.Kind == MailJobKinds.EmbedMessages && job.Status == WorkItemStatus.Queued);
        await test.RunAsync(Guid.Parse(queued.Id));
    }

    internal static async Task<string> ReconnectAsync(InboxDatabaseTest test, string provider, string alias, string subject)
    {
        var accounts = test.Alice.AccountConnections();
        var target = await accounts.GetReconnectTargetAsync(provider, alias, default);
        return await accounts.SaveAsync(provider, target, new ProviderAccount(subject, $"{subject}@example.test"),
            new DelegatedTokens($"synthetic-access-{subject}", "synthetic-refresh", DateTimeOffset.UtcNow.AddHours(1),
                InboxDatabaseTest.GoogleClientId), default, access: MailAccountAccess.Read);
    }

    /// <summary>A completed cleanup preview and a prepared mailbox operation on one connection.</summary>
    private static async Task<(CleanupPlanView Plan, string Prepared)> PrepareAsync(InboxDatabaseTest test, Guid owner, string alias)
    {
        var plan = await PreviewAsync(test, alias, owner);
        var prepared = Read(await test.For(owner).Mail.Operations.PrepareReviewAsync(alias, "Inbox", 1),
            "operationId");
        return (plan, prepared);
    }

    /// <summary>Whether the preview job and its prepared operation still exist for the owner.</summary>
    private static async Task<bool> PreviewStateAsync(InboxDatabaseTest test, Guid owner, (CleanupPlanView Plan, string Prepared) preview)
    {
        var scope = test.For(owner);
        var job = await scope.Jobs.GetByIdAsync(preview.Plan.Id.ToString()) is not null;
        var status = Read(await scope.Mail.Operations.ConfirmReviewAsync(preview.Prepared,
            preview.Plan.MailboxAlias, dryRun: true), "status");
        Assert.Equal(job ? "confirmed-dry-run" : "not-found", status);
        return job;
    }

    private static string Read(string json, string property) =>
        System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty(property).GetString()!;

    private static CleanupGroupView NewsGroup(CleanupPlanView plan) =>
        plan.Groups.Single(g => g.DestinationId == GmailCleanupDestination.Archive
            && g.Sender.Contains("news@", StringComparison.OrdinalIgnoreCase));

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
