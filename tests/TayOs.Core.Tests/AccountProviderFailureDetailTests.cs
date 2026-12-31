using TayOs.Accounts;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class AccountProviderFailureDetailTests
{
    [Theory]
    [InlineData("", 0)]
    [InlineData("todo.shopping list", 0)]
    [InlineData("Bearer abc/def=", 0)]
    [InlineData("todo.\u0161", 0)]
    [InlineData("a", AccountProviderFailureDetail.MaxSourceIdLength + 1)]
    public void AMissingSourceRejectsAnIdThatIsNotAPlainIdentifierWithinTheLimit(string sourceId, int repeat)
    {
        // Arrange
        var id = repeat == 0 ? sourceId : string.Concat(Enumerable.Repeat(sourceId, repeat));

        // Act & Assert
        Assert.Throws<ArgumentException>(() => AccountProviderFailureDetail.MissingSource(id));
    }

    [Fact]
    public void TheDescriptionUsesFixedWordingAndReplacesControlCharactersInTheName()
    {
        // Arrange
        var detail = AccountProviderFailureDetail.MissingSource("todo.shopping");

        // Act
        var text = detail.Describe("Shop\nping\t");

        // Assert
        Assert.Equal("The source \"Shop ping\" no longer exists or has no state in the provider. Remove or disable it there, then refresh.",
            text);
    }

    [Fact]
    public void ADetailNeverChangesTheExceptionMessage()
    {
        // Arrange
        var detail = AccountProviderFailureDetail.MissingSource("todo.shopping");

        // Act
        var failure = new AccountProviderException(AccountProviderFailure.Transient) { Detail = detail };

        // Assert
        Assert.Equal(nameof(AccountProviderFailure.Transient), failure.Message);
        Assert.DoesNotContain("todo.shopping", failure.ToString());
    }
}
