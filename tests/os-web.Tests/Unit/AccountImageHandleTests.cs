using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Images;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AccountImageHandleTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Revision = Guid.NewGuid();
    private static readonly ImageRef Image = new("asset-1", ImageVariant.Preview);

    [Fact]
    public async Task AHandleVerifiesForItsOwnerAndGrantRevision()
    {
        // Arrange
        var handles = Handles(new FakeImageHandleKeyStore(), new FakeTimeProvider(Start));
        var handle = await handles.CreateAsync(Owner, "photos", Revision, Image, default);

        // Act
        var verified = await VerifyAsync(handles, handle, Owner, Revision);

        // Assert
        Assert.True(verified);
        Assert.True(AccountImageHandles.TryRead(handle, out var parsed));
        Assert.Equal(("photos", Image), (parsed.Alias, parsed.Image));
    }

    [Fact]
    public async Task AnotherOwnerOrAReconnectedAccountCannotUseTheHandle()
    {
        // Arrange
        var handles = Handles(new FakeImageHandleKeyStore(), new FakeTimeProvider(Start));
        var handle = await handles.CreateAsync(Owner, "photos", Revision, Image, default);

        // Act
        var otherOwner = await VerifyAsync(handles, handle, Guid.NewGuid(), Revision);
        var reconnected = await VerifyAsync(handles, handle, Owner, Guid.NewGuid());

        // Assert
        Assert.False(otherOwner);
        Assert.False(reconnected);
    }

    [Theory]
    [InlineData(2, "p", "t")]
    [InlineData(3, null, "b3RoZXI")]
    [InlineData(4, null, "YXNzZXQtMg")]
    [InlineData(1, null, "1")]
    public async Task ChangingAnyFieldBreaksTheHandle(int field, string? expected, string replacement)
    {
        // Arrange
        var handles = Handles(new FakeImageHandleKeyStore(), new FakeTimeProvider(Start));
        var parts = (await handles.CreateAsync(Owner, "photos", Revision, Image, default))!.Split('.');
        if (expected is not null)
            Assert.Equal(expected, parts[field]);
        parts[field] = replacement;

        // Act
        var verified = await VerifyAsync(handles, string.Join('.', parts), Owner, Revision);

        // Assert
        Assert.False(verified);
    }

    [Theory]
    [InlineData("")]
    [InlineData("v2.1.t.cGhvdG9z.YQ.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v1.1.x.cGhvdG9z.YQ.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v1.-1.t.cGhvdG9z.YQ.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v1.1.t.cGhvdG9z.YQ==.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v1.1.t.cGhvdG9z.YR.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v1.1.t.cGhvdG9z.YQ.AAAA")]
    [InlineData("v1.1.t..YQ.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v1.1.t.cGhvdG9z.YQ.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA.extra")]
    [InlineData("v1.1.t.CQ.YQ.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v1.1.t.cGhvdG9z.IGE.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v1.1.t.cGhvdG9z.wyg.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void MalformedOrNonCanonicalHandlesDoNotParse(string handle)
    {
        // Arrange
        var text = handle;

        // Act
        var parsed = AccountImageHandles.TryRead(text, out _);

        // Assert
        Assert.False(parsed);
    }

    [Fact]
    public void AnOverlongHandleDoesNotParse()
    {
        // Arrange
        var handle = "v1.1.t.cGhvdG9z." + new string('A', AccountImageHandles.MaxLength) + ".AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

        // Act
        var parsed = AccountImageHandles.TryRead(handle, out _);

        // Assert
        Assert.False(parsed);
    }

    [Fact]
    public async Task APreviousKeyVerifiesOnlyThroughTheOverlap()
    {
        // Arrange
        var clock = new FakeTimeProvider(Start);
        var handles = Handles(new FakeImageHandleKeyStore(), clock);
        var handle = await handles.CreateAsync(Owner, "photos", Revision, Image, default);
        clock.SetUtcNow(NextPeriod + ImageHandleKeyRing.Overlap - TimeSpan.FromMinutes(1));
        var duringOverlap = await VerifyAsync(handles, handle, Owner, Revision);

        // Act
        clock.SetUtcNow(NextPeriod + ImageHandleKeyRing.Overlap);
        var afterOverlap = await VerifyAsync(handles, handle, Owner, Revision);

        // Assert
        Assert.True(duringOverlap);
        Assert.False(afterOverlap);
    }

    [Fact]
    public async Task ANewPeriodSignsWithANewKeyAndPrunesRetiredOnes()
    {
        // Arrange
        var store = new FakeImageHandleKeyStore();
        var clock = new FakeTimeProvider(Start);
        var handles = Handles(store, clock);
        var first = await handles.CreateAsync(Owner, "photos", Revision, Image, default);
        clock.SetUtcNow(NextPeriod);
        await handles.CreateAsync(Owner, "photos", Revision, Image, default);

        // Act
        clock.SetUtcNow(NextPeriod + ImageHandleKeyRing.RotationPeriod);
        var third = await handles.CreateAsync(Owner, "photos", Revision, Image, default);

        // Assert
        Assert.NotEqual(first!.Split('.')[1], third!.Split('.')[1]);
        Assert.Equal([ImageHandleKeyRing.PeriodOf(clock.GetUtcNow()) - 1, ImageHandleKeyRing.PeriodOf(clock.GetUtcNow())],
            store.Keys.Keys.Order());
    }

    [Fact]
    public async Task AReplicaThatLosesTheRaceToSaveAKeyUsesTheWinningKey()
    {
        // Arrange
        var store = new FakeImageHandleKeyStore();
        var clock = new FakeTimeProvider(Start);
        var winner = Handles(store, clock);
        store.BeforeAdd = () => winner.CreateAsync(Owner, "photos", Revision, Image, default).AsTask();
        var loser = Handles(store, clock);

        // Act
        var handle = await loser.CreateAsync(Owner, "photos", Revision, Image, default);

        // Assert
        Assert.Single(store.Keys);
        Assert.True(await VerifyAsync(winner, handle, Owner, Revision));
    }

    [Fact]
    public async Task AHandleSignedByOneReplicaVerifiesOnAnother()
    {
        // Arrange
        var store = new FakeImageHandleKeyStore();
        var clock = new FakeTimeProvider(Start);
        var handle = await Handles(store, clock).CreateAsync(Owner, "photos", Revision, Image, default);
        var other = Handles(store, clock);

        // Act
        var verified = await VerifyAsync(other, handle, Owner, Revision);

        // Assert
        Assert.True(verified);
    }

    [Fact]
    public async Task AKeyThatCannotBeUnprotectedSignsNothing()
    {
        // Arrange
        var store = new FakeImageHandleKeyStore();
        var clock = new FakeTimeProvider(Start);
        await Handles(store, clock).CreateAsync(Owner, "photos", Revision, Image, default);
        var otherProtection = Handles(store, clock, new EphemeralDataProtectionProvider());

        // Act
        var handle = await otherProtection.CreateAsync(Owner, "photos", Revision, Image, default);

        // Assert
        Assert.Null(handle);
    }

    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(
        (long)ImageHandleKeyRing.RotationPeriod.TotalSeconds * 700) + TimeSpan.FromDays(3);

    private static DateTimeOffset NextPeriod => DateTimeOffset.FromUnixTimeSeconds(
        (long)ImageHandleKeyRing.RotationPeriod.TotalSeconds * 701);

    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();

    private static AccountImageHandles Handles(FakeImageHandleKeyStore store, TimeProvider clock,
        IDataProtectionProvider? protection = null) =>
        new(new ImageHandleKeyRing(store, protection ?? Protection, clock, NullLogger<ImageHandleKeyRing>.Instance));

    private static async Task<bool> VerifyAsync(AccountImageHandles handles, string? handle, Guid owner, Guid revision) =>
        AccountImageHandles.TryRead(handle, out var parsed) && await handles.VerifyAsync(owner, revision, parsed, default);
}

/// <summary>An in-memory image handle key store shared by replicas in a test.</summary>
internal sealed class FakeImageHandleKeyStore : IImageHandleKeyStore
{
    public SortedDictionary<int, ImageHandleKeyRecord> Keys { get; } = [];
    public Func<Task>? BeforeAdd { get; set; }

    public Task<IReadOnlyList<ImageHandleKeyRecord>> ReadAsync(int minimumId, CancellationToken ct)
    {
        lock (Keys)
            return Task.FromResult<IReadOnlyList<ImageHandleKeyRecord>>([.. Keys.Values.Where(key => key.Id >= minimumId)]);
    }

    public async Task<bool> TryAddAsync(ImageHandleKeyRecord key, CancellationToken ct)
    {
        if (BeforeAdd is { } before)
        {
            BeforeAdd = null;
            await before();
        }
        lock (Keys)
            return Keys.TryAdd(key.Id, key);
    }

    public Task PruneAsync(int minimumId, CancellationToken ct)
    {
        lock (Keys)
        {
            foreach (var id in Keys.Keys.Where(id => id < minimumId).ToArray())
                Keys.Remove(id);
        }
        return Task.CompletedTask;
    }
}
