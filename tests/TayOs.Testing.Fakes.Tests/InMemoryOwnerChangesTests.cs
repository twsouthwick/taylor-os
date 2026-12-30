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
    public void ADeadlineInvalidatesItsWatchWithoutRecordingAWrite()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var topic = new ChangeTopic("places");
        using var feed = new InMemoryOwnerChanges();
        var token = feed.ForOwner(owner).Watch(topic);

        // Act
        feed.Expire(owner, topic);

        // Assert
        Assert.True(token.HasChanged);
        Assert.Empty(feed.Published);
    }
}
