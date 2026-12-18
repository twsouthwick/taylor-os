using TayOs.Services;
using Xunit;

namespace TayOs.Data.Tests;

[Trait("Category", "Unit")]
public sealed class MessageActionItemMarkTests
{
    private static readonly DateTimeOffset Marked = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AnOldMarkIsKeptUntilItsItemHasBeenMissingForTheRetentionPeriod()
    {
        // Marked long before its item first drops out of a refresh.
        var mark = new MessageActionItemStateRecord { ItemKey = "a", State = "done", UpdatedAtUtc = Marked };
        var missing = Marked.AddDays(60);

        Assert.True(MessageDigestStore.KeepMark(mark, present: false, missing));
        Assert.Equal(missing, mark.MissingSinceUtc);
        Assert.True(MessageDigestStore.KeepMark(mark, present: false, missing + MessageDigestStore.StateRetention));
        Assert.Equal(missing, mark.MissingSinceUtc);

        // Coming back within the period keeps the mark and restarts the clock the next time it goes missing.
        Assert.True(MessageDigestStore.KeepMark(mark, present: true, missing.AddDays(29)));
        Assert.Null(mark.MissingSinceUtc);
        Assert.True(MessageDigestStore.KeepMark(mark, present: false, missing.AddDays(40)));
        Assert.Equal(missing.AddDays(40), mark.MissingSinceUtc);

        Assert.False(MessageDigestStore.KeepMark(mark, present: false,
            missing.AddDays(40) + MessageDigestStore.StateRetention + TimeSpan.FromSeconds(1)));
    }
}
