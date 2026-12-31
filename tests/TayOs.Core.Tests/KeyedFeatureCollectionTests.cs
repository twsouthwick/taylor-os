using Microsoft.AspNetCore.Http.Features;
using TayOs.Services;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class KeyedFeatureCollectionTests
{
    [Fact]
    public void KeysAreOrdinalAndIndependentByType()
    {
        // Arrange
        var features = CreateFeatures();
        var otherType = new object();
        features.AddKeyed("a", otherType);

        // Act
        var value = features.GetKeyed<string>("a");

        // Assert
        Assert.Equal("first", value);
        Assert.Same(otherType, features.GetKeyed<object>("a"));
        Assert.Null(features.GetKeyed<string>("missing"));
        Assert.Equal("unkeyed", features.Get<string>());
        Assert.Equal(["first", "second"], features.GetAll<string>());
    }

    [Fact]
    public void TryingToAddADuplicateKeyKeepsTheOriginalValue()
    {
        // Arrange
        var features = CreateFeatures();

        // Act
        var added = features.TryAddKeyed("a", "replacement");

        // Assert
        Assert.False(added);
        Assert.Equal("first", features.GetKeyed<string>("a"));
    }

    [Fact]
    public void AddingADuplicateKeyThrows()
    {
        // Arrange
        var features = CreateFeatures();

        // Act & Assert
        Assert.Throws<ArgumentException>(() => features.AddKeyed("a", "replacement"));
    }

    private static FeatureCollection CreateFeatures()
    {
        var features = new FeatureCollection();
        features.Set("unkeyed");
        features.AddKeyed("a", "first");
        features.AddKeyed("A", "second");
        return features;
    }

    [Fact]
    public void RemovingAndReaddingPutsTheEntryLastWithoutChangingSnapshots()
    {
        // Arrange
        var features = CreateFeatures();
        var snapshot = new ReadOnlyFeatureCollection(features);

        // Act
        var (removed, removedAgain, afterRemoving, added) = RemoveAndReadd();

        // Assert
        Assert.True(removed);
        Assert.False(removedAgain);
        Assert.Null(afterRemoving);
        Assert.True(added);
        Assert.Equal(["second", "new first"], features.GetAll<string>());
        Assert.Equal(["first", "second"], snapshot.GetAll<string>());

        (bool Removed, bool RemovedAgain, string? AfterRemoving, bool Added) RemoveAndReadd()
        {
            var removed = features.RemoveKeyed<string>("a");
            var removedAgain = features.RemoveKeyed<string>("a");
            var afterRemoving = features.GetKeyed<string>("a");
            return (removed, removedAgain, afterRemoving, features.TryAddKeyed("a", "new first"));
        }
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("missing", false)]
    public void RemovingAKeyReportsWhetherItExisted(string key, bool existed)
    {
        // Arrange
        var features = CreateFeatures();

        // Act
        var removed = features.RemoveKeyed<string>(key);

        // Assert
        Assert.Equal(existed, removed);
        Assert.Null(features.GetKeyed<string>(key));
    }

    [Fact]
    public void RemovingAKeyFromASnapshotThrowsAndKeepsTheValue()
    {
        // Arrange
        var snapshot = new ReadOnlyFeatureCollection(CreateFeatures());

        // Act
        var exception = Record.Exception(() => snapshot.RemoveKeyed<string>("a"));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.Equal("first", snapshot.GetKeyed<string>("a"));
    }
}
