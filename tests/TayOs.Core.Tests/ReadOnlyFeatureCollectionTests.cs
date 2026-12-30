using TayOs.Services;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class ReadOnlyFeatureCollectionTests
{
    [Fact]
    public void BoundFeaturesAreACopyThatRejectsChanges()
    {
        // Arrange
        var source = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        source.Set<IFeatureA>(new FeatureA());

        // Act
        var features = new ReadOnlyFeatureCollection(source);
        source.Set<IFeatureB>(new FeatureB());

        // Assert
        Assert.True(features.IsReadOnly);
        Assert.NotNull(features.Get<IFeatureA>());
        Assert.Null(features.Get<IFeatureB>());
        Assert.Throws<InvalidOperationException>(() => features.Set<IFeatureB>(new FeatureB()));
    }

    public interface IFeatureA;
    public interface IFeatureB;
    private sealed class FeatureA : IFeatureA;
    private sealed class FeatureB : IFeatureB;
}
