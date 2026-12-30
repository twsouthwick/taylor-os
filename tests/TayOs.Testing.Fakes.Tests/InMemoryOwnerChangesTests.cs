using TayOs.Models;
using Xunit;

namespace TayOs.Testing.Fakes.Tests;

[Trait("Category", "Unit")]
public sealed class InMemoryOwnerChangesTests
{
    [Fact]
    public void AWriteInvalidatesOnlyItsOwnersExactAndBroadWatches()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var broad = new ChangeTopic("places");
        var exact = broad with { Alias = "1" };
        using var feed = new InMemoryOwnerChanges();
        var changes = feed.ForOwner(owner);
        var owned = changes.Watch(exact);
        var all = changes.Watch(broad);
        var sibling = changes.Watch(broad with { Alias = "2" });
        var unowned = feed.ForOwner(other).Watch(exact);

        // Act
        feed.Publish(owner, exact);

        // Assert
        Assert.True(owned.HasChanged);
        Assert.True(all.HasChanged);
        Assert.False(sibling.HasChanged);
        Assert.False(unowned.HasChanged);
        Assert.False(changes.Watch(exact).HasChanged);
        Assert.Equal((owner, exact), Assert.Single(feed.Published));
    }

    [Fact]
    public void AnAliasDeadlineExpiresOnlyItsOwnWatchWithoutRecordingAWrite()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var broad = new ChangeTopic("places");
        var alias = broad with { Alias = "1" };
        using var feed = new InMemoryOwnerChanges();
        var changes = feed.ForOwner(owner);
        var exact = changes.Watch(alias);
        var all = changes.Watch(broad);

        // Act
        feed.Expire(owner, alias);

        // Assert
        Assert.True(exact.HasChanged);
        Assert.False(all.HasChanged);
        Assert.Empty(feed.Published);
    }
}
