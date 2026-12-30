using NSubstitute;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class UserDisplayPreferencesTests
{
    [Fact]
    public async Task AnUnrecognizedDisplayTimeZoneIsRejectedBeforeAccessingOwnerStorage()
    {
        // Arrange
        var user = Substitute.For<ITayOsUser>();
        var changes = Substitute.For<IOwnerChangePublisher>();
        IUserDisplayPreferences preferences = new UserDisplayPreferences(user, changes);

        // Act
        await Assert.ThrowsAsync<UnknownDisplayPreferenceException>(
            () => preferences.SetTimeZoneAsync("Not/AZone", default));

        // Assert
        Assert.Empty(user.ReceivedCalls());
        Assert.Empty(changes.ReceivedCalls());
    }
}
