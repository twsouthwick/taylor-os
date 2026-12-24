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
        var features = new FeatureCollection();
        var otherType = new object();
        features.Set("unkeyed");
        features.AddKeyed("a", "first");
        features.AddKeyed("A", "second");
        features.AddKeyed("a", otherType);

        Assert.False(features.TryAddKeyed("a", "replacement"));
        Assert.Throws<ArgumentException>(() => features.AddKeyed("a", "replacement"));
        Assert.Equal("first", features.GetKeyed<string>("a"));
        Assert.Same(otherType, features.GetKeyed<object>("a"));
        Assert.Null(features.GetKeyed<string>("missing"));
        Assert.Equal("unkeyed", features.Get<string>());
        Assert.Equal(["first", "second"], features.GetAll<string>());
    }

    [Fact]
    public void RemovingAndReaddingPutsTheEntryLastWithoutChangingSnapshots()
    {
        var features = new FeatureCollection();
        features.AddKeyed("first", "one");
        features.AddKeyed("second", "two");
        var snapshot = new ReadOnlyFeatureCollection(features);

        Assert.True(features.RemoveKeyed<string>("first"));
        Assert.False(features.RemoveKeyed<string>("first"));
        Assert.Null(features.GetKeyed<string>("first"));
        Assert.True(features.TryAddKeyed("first", "new one"));
        Assert.Equal(["two", "new one"], features.GetAll<string>());
        Assert.Equal(["one", "two"], snapshot.GetAll<string>());
        Assert.Throws<InvalidOperationException>(() => snapshot.RemoveKeyed<string>("first"));
        Assert.Equal("one", snapshot.GetKeyed<string>("first"));
    }
}
