using Microsoft.AspNetCore.DataProtection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// Database-free <see cref="InboxStore"/> contracts. Queries, transactions and the locks that make fences atomic are
/// covered against PostgreSQL in <c>TayOs.Data.IntegrationTests</c>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class InboxStoreTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private readonly ProtectedCache _cache = new(new EphemeralDataProtectionProvider());

    [Theory]
    [InlineData(true, nameof(JobLeaseState.Held), nameof(InboxWriteResult.Saved))]
    [InlineData(true, nameof(JobLeaseState.CancelRequested), nameof(InboxWriteResult.CancelRequested))]
    [InlineData(true, nameof(JobLeaseState.Lost), nameof(InboxWriteResult.LeaseLost))]
    [InlineData(false, nameof(JobLeaseState.Held), nameof(InboxWriteResult.ConnectionChanged))]
    [InlineData(false, nameof(JobLeaseState.CancelRequested), nameof(InboxWriteResult.ConnectionChanged))]
    [InlineData(false, nameof(JobLeaseState.Lost), nameof(InboxWriteResult.ConnectionChanged))]
    public void ASupersededGrantIsReportedBeforeTheLeaseState(bool grantIsCurrent, string lease, string expected) =>
        Assert.Equal(Enum.Parse<InboxWriteResult>(expected), InboxStore.FenceResult(grantIsCurrent, Enum.Parse<JobLeaseState>(lease)));

    [Theory]
    [InlineData(nameof(InboxWriteResult.Saved), false, true)]
    [InlineData(nameof(InboxWriteResult.CancelRequested), false, true)]
    [InlineData(nameof(InboxWriteResult.ConnectionChanged), false, false)]
    [InlineData(nameof(InboxWriteResult.LeaseLost), false, false)]
    [InlineData(nameof(InboxWriteResult.Saved), true, false)]
    [InlineData(nameof(InboxWriteResult.CancelRequested), true, true)]
    [InlineData(nameof(InboxWriteResult.ConnectionChanged), true, false)]
    [InlineData(nameof(InboxWriteResult.LeaseLost), true, false)]
    public void OnlyTheCurrentGrantAndAttemptCanRecordAFailure(string fenced, bool onlyIfCancelRequested, bool expected) =>
        Assert.Equal(expected, InboxStore.CanRecordFailure(Enum.Parse<InboxWriteResult>(fenced), onlyIfCancelRequested));

    [Fact]
    public async Task AFenceForAnotherOwnersLeaseIsRejectedBeforeTheDatabaseIsOpened()
    {
        var database = new UnusedDbContextFactory();
        var user = new DataTestCurrentUser(Owner);
        var store = new InboxStore(new UserDbContextFactory(user, new OwnerDatabase(database)), TimeProvider.System, _cache,
            new OwnerChanges(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance), user);
        var otherOwnersFence = new InboxWriteFence(Guid.NewGuid(), new JobLease(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()));
        var batch = new InboxSyncBatch([Message("a", "Synthetic")], [], true, "cursor", false);

        Assert.Equal(InboxWriteResult.LeaseLost, (await store.ApplyAsync("personal", batch, otherOwnersFence, default)).Result);
        Assert.False(await store.RecordFailureAsync("personal", InboxSyncStatus.Failed, "x", otherOwnersFence, default));
        Assert.Equal(0, database.Attempts);
    }

    [Fact]
    public void ContentIdsBindTheMailboxVersionAndMessage()
    {
        var id = InboxStore.ContentId("personal", 7, "provider:id:with:colons");

        Assert.True(InboxStore.TryParseContentId(id, "personal", out var alias, out var version, out var messageId));
        Assert.Equal(("personal", 7, "provider:id:with:colons"), (alias, version, messageId));
        Assert.True(InboxStore.TryParseContentId(id, null, out _, out _, out _));
        Assert.False(InboxStore.TryParseContentId(id, "work", out _, out _, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("personal:1")]
    [InlineData("personal:one:a")]
    [InlineData("personal:-1:a")]
    [InlineData("personal: 1:a")]
    [InlineData("personal:+1:a")]
    public void MalformedContentIdsAreRejected(string value) =>
        Assert.False(InboxStore.TryParseContentId(value, null, out _, out _, out _));

    [Fact]
    public void ARationaleIsTruncatedWithoutSplittingACharacter()
    {
        Assert.Equal(new string('a', 299), InboxStore.CleanRationale(new string('a', 299) + "\U0001F600"));
        Assert.Equal(new string('a', 298) + "\U0001F600", InboxStore.CleanRationale(new string('a', 298) + "\U0001F600 tail"));
        Assert.Equal(InboxStore.MaxRationaleLength, InboxStore.CleanRationale(new string('b', 1000)).Length);
        Assert.Equal("Check this\uFFFD", InboxStore.CleanRationale("Check this\uD83D"));
        Assert.Equal("Line one  line two", InboxStore.CleanRationale("Line one\n\u0000line two\u200B"));
    }

    private static InboxMessage Message(string id, string subject) =>
        new(id, $"Sender {id} <{id}@example.test>", subject, Now, false, $"Preview of {subject}");
}
