using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Ski;
using TayOs.Mountains;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Ski;

[Trait("Category", "Unit")]
public sealed class SkiResortsSectionTests
{
    [Fact]
    public async Task SavedResortsCountAsASourceAndShowTheSkiPane()
    {
        var user = Substitute.For<ITayOsUser>();
        var features = new FeatureCollection();
        user.Features.Returns(features);
        var entries = Substitute.For<IUserSkiResorts>();
        features.Set(entries);
        var resort = Substitute.For<ISkiResort>();
        var saved = true;
        entries.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (saved)
                features.SetKeyed("1", resort);
            else
                features.RemoveKeyed<ISkiResort>("1");
            return Task.FromResult<IReadOnlyList<ISkiResort>>(saved ? [resort] : []);
        });
        var failures = Substitute.For<IPaneFailures>();
        var configured = new SkiResortsSection().ConfiguredWhen;
        var visible = new SkiPaneView().Visibility.Requirement!;

        Assert.Empty(features.GetAll<ISkiResort>());
        Assert.True(await configured.ReadAsync(user, failures, NullLogger.Instance, default));
        Assert.True(await visible.ReadAsync(user, failures, NullLogger.Instance, default));

        saved = false;
        Assert.False(await configured.ReadAsync(user, failures, NullLogger.Instance, default));
        Assert.False(await visible.ReadAsync(user, failures, NullLogger.Instance, default));
    }
}
