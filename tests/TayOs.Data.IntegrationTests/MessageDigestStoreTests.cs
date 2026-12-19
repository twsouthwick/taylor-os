using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.Infrastructure.InboxDataTest;

namespace TayOs.Tests;

/// <summary>
/// <see cref="MessageDigestStore"/> behavior that needs PostgreSQL: owner isolation, replacing and replaying a digest
/// under the job lease, protected text at rest, and removal with a connection.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class MessageDigestStoreTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Generated = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task ADigestIsReplacedOwnerScopedAndReplayedWithoutDuplicates()
    {
        await using var test = await CreateAsync(postgres);
        var work = await test.ConnectAsync(test.OwnerId, "graph", "alice-work");
        var home = await test.ConnectAsync(test.OwnerId, "google", "alice-home");
        var budget = Thread("mail.budget", work, "Dana needs budget approval.", needsYou: true);
        var dinner = Thread("mail.dinner", home, "Alex proposes dinner.");
        var digest = Digest([new DigestTopic("Work", [budget.Key]), new DigestTopic("Personal", [dinner.Key])], budget, dinner);

        // A replayed save from the same job leaves one copy.
        var lease = await WithDigestLeaseAsync(test, test.OwnerId, async lease =>
        {
            await test.Digests.SaveAsync(lease, digest, default);
            await test.Digests.SaveAsync(lease, digest, default);
        });

        var saved = Assert.IsType<MessageDigest>(await test.Digests.ReadAsync(test.OwnerId, default));
        Assert.Equal((lease.JobId, "model-1", "v1", Generated), (saved.JobId, saved.Model, saved.PromptVersion, saved.GeneratedAtUtc));
        Assert.Equal([("Work", new[] { budget.Key }), ("Personal", new[] { dinner.Key })],
            saved.Topics.Select(topic => (topic.Title, topic.ThreadKeys.ToArray())));
        Assert.Equal([budget, dinner], saved.Threads);
        Assert.Null(await test.Digests.ReadAsync(test.OtherOwnerId, default));

        await using (var db = await test.Scoped.CreateDbContextAsync(test.OwnerId))
        {
            var rows = await db.MessageDigestThreads.AsNoTracking().ToListAsync();
            Assert.Equal(2, rows.Count);
            // Subjects, summaries and topic titles contain spaces; their protected forms never do.
            Assert.All(rows, row => Assert.DoesNotContain(' ', row.Summary + row.Subject));
            Assert.DoesNotContain(' ', (await db.MessageDigests.SingleAsync()).Topics);
        }

        // A refresh that drops a thread removes its summary.
        await WithDigestLeaseAsync(test, test.OwnerId, lease =>
            test.Digests.SaveAsync(lease, Digest([new DigestTopic("Personal", [dinner.Key])], dinner), default));
        Assert.Equal([dinner.Key], (await test.Digests.ReadAsync(test.OwnerId, default))!.Threads.Select(thread => thread.Key));

        // Removing a connection removes its summaries and empties their topics.
        await test.Accounts.RemoveAsync(test.OwnerId, home, default);
        var afterRemoval = (await test.Digests.ReadAsync(test.OwnerId, default))!;
        Assert.Empty(afterRemoval.Threads);
        Assert.Empty(afterRemoval.Topics);
    }

    [PostgresFact]
    public async Task ADigestIsSavedOnlyUnderTheOwnersHeldLease()
    {
        await using var test = await CreateAsync(postgres);
        var work = await test.ConnectAsync(test.OwnerId, "graph", "alice-work");
        var chat = await test.ConnectAsync(test.OtherOwnerId, "test-chat", "bob-room");
        var thread = Thread("mail.budget", work, "Budget.");
        var digest = Digest([new DigestTopic("Work", [thread.Key])], thread);
        var privateThread = Thread("synthetic:release", chat, "Bob's release plan.");
        var privateItem = Item(privateThread, "Send the release checklist", ActionItemAssignee.Me, null);
        var privateDigest = Digest([new DigestTopic("Release", [privateThread.Key])], privateThread) with { ActionItems = [privateItem] };
        var bobsLease = await WithDigestLeaseAsync(test, test.OtherOwnerId, lease => test.Digests.SaveAsync(lease, privateDigest, default));
        var (_, lease) = await ClaimDigestAsync(test, test.OwnerId);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            test.Digests.SaveAsync(lease with { OwnerId = test.OtherOwnerId }, digest, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            test.Digests.SaveAsync(lease with { Token = Guid.NewGuid() }, digest, default));

        // Even a valid job for Alice cannot save threads or action items under Bob's connection.
        await test.Digests.SaveAsync(lease, privateDigest, default);
        var alices = Assert.IsType<MessageDigest>(await test.Digests.ReadAsync(test.OwnerId, default));
        Assert.Equal(lease.JobId, alices.JobId);
        Assert.Empty(alices.Topics);
        Assert.Empty(alices.Threads);
        Assert.Empty(alices.ActionItems);

        Assert.True(await test.Queue.CancelAsync(test.OwnerId, lease.JobId, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => test.Digests.SaveAsync(lease, digest, default));

        Assert.Empty((await test.Digests.ReadAsync(test.OwnerId, default))!.Threads);
        var bobs = Assert.IsType<MessageDigest>(await test.Digests.ReadAsync(test.OtherOwnerId, default));
        Assert.Equal(bobsLease.JobId, bobs.JobId);
        Assert.Equal(privateThread, Assert.Single(bobs.Threads));
        Assert.Equal(privateItem, Assert.Single(bobs.ActionItems));
    }

    [PostgresFact]
    public async Task TwoOwnersKeepSeparateDigestsAndMarksEvenWithCollidingKeys()
    {
        await using var test = await CreateAsync(postgres);
        var alice = test.OwnerId;
        var bob = test.OtherOwnerId;
        // The current digest schema uses the existing owner/connection registry even for the test source.
        var aliceAlias = await test.ConnectAsync(alice, "test-chat", "alice-room");
        var bobAlias = await test.ConnectAsync(bob, "test-chat", "bob-room");
        const string sharedKey = "synthetic:collision";
        var aliceThread = Thread("synthetic:alice", aliceAlias, "Alice's notes.") with { Key = sharedKey };
        var bobThread = Thread("synthetic:bob", bobAlias, "Bob's notes.") with { Key = sharedKey };
        var aliceItem = Item(aliceThread, "Post the checklist", ActionItemAssignee.Me, new DateOnly(2026, 12, 18));
        var bobItem = Item(bobThread, aliceItem.Action, ActionItemAssignee.Other, null);
        var bobOnly = Item(bobThread, "Book Bob's room", ActionItemAssignee.Me, null);

        await WithDigestLeaseAsync(test, alice, lease => test.Digests.SaveAsync(lease,
            Digest([new DigestTopic("Alice's release", [sharedKey])], aliceThread) with { ActionItems = [aliceItem] }, default));
        await WithDigestLeaseAsync(test, bob, lease => test.Digests.SaveAsync(lease,
            Digest([new DigestTopic("Bob's release", [sharedKey])], bobThread) with { ActionItems = [bobItem, bobOnly] }, default));

        Assert.True(await test.Digests.SetActionItemStateAsync(alice, aliceItem.Key, ActionItemState.Done, Generated, default));
        Assert.True(await test.Digests.SetActionItemStateAsync(bob, bobItem.Key, ActionItemState.Dismissed, Generated, default));
        Assert.False(await test.Digests.SetActionItemStateAsync(alice, bobOnly.Key, ActionItemState.Done, Generated, default));
        Assert.False(await test.Digests.SetActionItemStateAsync(alice, bobOnly.Key, ActionItemState.Dismissed, Generated, default));

        var alices = Assert.IsType<MessageDigest>(await test.Digests.ReadAsync(alice, default));
        Assert.Equal("Alice's release", Assert.Single(alices.Topics).Title);
        Assert.Equal(aliceThread, Assert.Single(alices.Threads));
        Assert.Equal(aliceItem, Assert.Single(alices.ActionItems));
        var bobs = Assert.IsType<MessageDigest>(await test.Digests.ReadAsync(bob, default));
        Assert.Equal("Bob's release", Assert.Single(bobs.Topics).Title);
        Assert.Equal(bobThread, Assert.Single(bobs.Threads));
        Assert.Equal([bobItem, bobOnly], bobs.ActionItems);

        Assert.Equal(KeyValuePair.Create(aliceItem.Key, ActionItemState.Done),
            Assert.Single(await test.Digests.ReadActionItemStatesAsync(alice, default)));
        Assert.Equal(KeyValuePair.Create(bobItem.Key, ActionItemState.Dismissed),
            Assert.Single(await test.Digests.ReadActionItemStatesAsync(bob, default)));

        Assert.True(await test.Digests.SetActionItemStateAsync(alice, aliceItem.Key, ActionItemState.Open, Generated, default));
        Assert.Empty(await test.Digests.ReadActionItemStatesAsync(alice, default));
        Assert.Equal(ActionItemState.Dismissed, (await test.Digests.ReadActionItemStatesAsync(bob, default))[bobItem.Key]);
    }

    [PostgresFact]
    public async Task ActionItemMarksAreOwnerScopedAndSurviveRefreshesByStableKey()
    {
        await using var test = await CreateAsync(postgres);
        var work = await test.ConnectAsync(test.OwnerId, "graph", "alice-work");
        var budget = Thread("mail.budget", work, "Dana needs budget approval.");
        var dinner = Thread("mail.dinner", work, "Alex proposes dinner.");
        var approve = Item(budget, "Approve the Q3 budget", ActionItemAssignee.Me, new DateOnly(2026, 12, 18));
        var slides = Item(budget, "Send the slides", ActionItemAssignee.Other, null);
        var reply = Item(dinner, "Reply about dinner", ActionItemAssignee.Unknown, null);
        var digest = Digest([new DigestTopic("All", [budget.Key, dinner.Key])], budget, dinner) with { ActionItems = [approve, slides, reply] };
        await WithDigestLeaseAsync(test, test.OwnerId, async lease =>
        {
            await test.Digests.SaveAsync(lease, digest, default);
            await test.Digests.SaveAsync(lease, digest, default);
        });

        Assert.Equal([approve, slides, reply], (await test.Digests.ReadAsync(test.OwnerId, default))!.ActionItems);
        await using (var db = await test.Scoped.CreateDbContextAsync(test.OwnerId))
        {
            var rows = await db.MessageActionItems.AsNoTracking().ToListAsync();
            Assert.Equal(3, rows.Count);
            Assert.All(rows, row => Assert.DoesNotContain(' ', row.Action));
        }

        Assert.True(await test.Digests.SetActionItemStateAsync(test.OwnerId, approve.Key, ActionItemState.Done, Generated, default));
        Assert.True(await test.Digests.SetActionItemStateAsync(test.OwnerId, reply.Key, ActionItemState.Dismissed, Generated, default));
        // Another owner can't mark or read this owner's items, and an unknown key isn't saved.
        Assert.False(await test.Digests.SetActionItemStateAsync(test.OtherOwnerId, slides.Key, ActionItemState.Done, Generated, default));
        Assert.False(await test.Digests.SetActionItemStateAsync(test.OwnerId, new string('f', 64), ActionItemState.Done, Generated, default));
        Assert.Empty(await test.Digests.ReadActionItemStatesAsync(test.OtherOwnerId, default));

        // A refresh that regenerates the same items keeps their marks; one that drops an item drops the item only.
        await WithDigestLeaseAsync(test, test.OwnerId, lease => test.Digests.SaveAsync(lease,
            Digest([new DigestTopic("All", [budget.Key, dinner.Key])], budget, dinner) with { ActionItems = [approve, reply] }, default));
        Assert.Equal([approve.Key, reply.Key], (await test.Digests.ReadAsync(test.OwnerId, default))!.ActionItems.Select(item => item.Key));
        var states = await test.Digests.ReadActionItemStatesAsync(test.OwnerId, default);
        Assert.Equal([(approve.Key, ActionItemState.Done), (reply.Key, ActionItemState.Dismissed)],
            states.OrderBy(pair => pair.Value).Select(pair => (pair.Key, pair.Value)));
        Assert.False(await test.Digests.SetActionItemStateAsync(test.OwnerId, slides.Key, ActionItemState.Done, Generated, default));

        // Reopening removes the mark.
        Assert.True(await test.Digests.SetActionItemStateAsync(test.OwnerId, approve.Key, ActionItemState.Open, Generated, default));
        Assert.Equal([reply.Key], (await test.Digests.ReadActionItemStatesAsync(test.OwnerId, default)).Keys);

        // Removing the connection removes its items with their threads.
        await test.Accounts.RemoveAsync(test.OwnerId, work, default);
        Assert.Empty((await test.Digests.ReadAsync(test.OwnerId, default))!.ActionItems);
    }

    [PostgresFact]
    public async Task AMarkIsForgottenOnlyAfterItsItemHasBeenMissingForTheRetentionPeriod()
    {
        await using var test = await CreateAsync(postgres);
        var work = await test.ConnectAsync(test.OwnerId, "graph", "alice-work");
        var budget = Thread("mail.budget", work, "Dana needs budget approval.");
        var approve = Item(budget, "Approve the Q3 budget", ActionItemAssignee.Me, null);
        var slides = Item(budget, "Send the slides", ActionItemAssignee.Other, null);
        async Task RefreshAsync(DateTimeOffset at, params DigestActionItem[] items) =>
            await WithDigestLeaseAsync(test, test.OwnerId, lease => test.Digests.SaveAsync(lease,
                Digest([new DigestTopic("Work", [budget.Key])], budget) with { GeneratedAtUtc = at, ActionItems = items }, default));

        await RefreshAsync(Generated, approve, slides);
        // Both were marked well over the retention period before either goes missing.
        var marked = Generated.AddDays(-60);
        Assert.True(await test.Digests.SetActionItemStateAsync(test.OwnerId, approve.Key, ActionItemState.Done, marked, default));
        Assert.True(await test.Digests.SetActionItemStateAsync(test.OwnerId, slides.Key, ActionItemState.Dismissed, marked, default));

        // Both drop out; the clock starts at that refresh, not at the mark.
        await RefreshAsync(Generated.AddDays(1));
        Assert.Equal(2, (await test.Digests.ReadActionItemStatesAsync(test.OwnerId, default)).Count);

        // One comes back within the period and keeps its mark; the other stays missing past it and is forgotten.
        await RefreshAsync(Generated.AddDays(30), approve);
        await RefreshAsync(Generated.AddDays(32), approve);
        var states = await test.Digests.ReadActionItemStatesAsync(test.OwnerId, default);
        Assert.Equal(ActionItemState.Done, Assert.Single(states, pair => pair.Key == approve.Key).Value);
        Assert.DoesNotContain(slides.Key, states.Keys);

        await RefreshAsync(Generated.AddDays(33), approve, slides);
        Assert.Equal([approve.Key], (await test.Digests.ReadActionItemStatesAsync(test.OwnerId, default)).Keys);
    }

    private static DigestActionItem Item(DigestThread thread, string action, ActionItemAssignee askedOf, DateOnly? due) =>
        new(DigestActionItem.KeyFor(thread.Key, action), thread.Key, action, askedOf, due);

    private static async Task<(JobSnapshot Job, JobLease Lease)> ClaimDigestAsync(InboxDataTest test, Guid ownerId)
    {
        var queued = await test.Queue.EnqueueAsync(ownerId, new TabWorkRequest(Guid.NewGuid().ToString("N"), "messages",
            "Refresh Messages digest", Kind: JobKind.DigestMessages), replaySafe: true, default);
        var claimed = Assert.IsType<JobSnapshot>(await test.SystemJobs.ClaimAsync(default));
        Assert.Equal(queued.Id, claimed.Id);
        return (claimed, new JobLease(ownerId, claimed.Id, claimed.LeaseToken));
    }

    /// <summary>Runs <paramref name="write"/> under a claimed digest job's lease, then completes the job.</summary>
    private static async Task<JobLease> WithDigestLeaseAsync(InboxDataTest test, Guid ownerId, Func<JobLease, Task> write)
    {
        var (job, lease) = await ClaimDigestAsync(test, ownerId);
        await write(lease);
        Assert.True(await test.Queue.FinishAsync(job, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));
        return lease;
    }

    private static DigestThread Thread(string key, string alias, string summary, bool needsYou = false) =>
        new($"{key}.{alias}", alias, $"Subject of {key}", needsYou, Received, new string('a', 64), summary);

    private static MessageDigest Digest(IReadOnlyList<DigestTopic> topics, params DigestThread[] threads) =>
        new(Guid.Empty, "model-1", "v1", Generated, topics, threads);
}
