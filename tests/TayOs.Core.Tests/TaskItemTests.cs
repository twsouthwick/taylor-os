using TayOs.Tasks;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class TaskItemTests
{
    [Theory]
    [InlineData("/issues/7")]
    [InlineData("http://tasks.example.test/issues/7")]
    [InlineData("https://user:password@tasks.example.test/issues/7")]
    public void ATaskLinkRejectsRelativeInsecureOrCredentialBearingUrls(string value)
    {
        // Arrange
        var link = new Uri(value, UriKind.RelativeOrAbsolute);

        // Act
        var error = Record.Exception(() => new TaskItem(new(new("account", "list"), "task"),
            new("Task", null, null), false, "v1") { Link = link });

        // Assert
        Assert.IsType<ArgumentException>(error);
    }
}
