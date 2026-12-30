using System.Text.Json;
using TayOs.Services;
using Xunit;
using static TayOs.Mail.Tests.MailTestHost;

namespace TayOs.Mail.Tests;

[Trait("Category", "Unit")]
public sealed class MailModuleTests
{
    [Theory]
    [InlineData("empty-move", "At least one messageId is required.")]
    [InlineData("no-destination", "destinationFolderId is required.")]
    [InlineData("empty-delete", "At least one messageId is required.")]
    [InlineData("no-folder", "folderId is required.")]
    [InlineData("no-approval", "operationId is required.")]
    public async Task AnIncompleteMailboxOperationIsRejectedWithoutPreparingAnApproval(string request, string expected)
    {
        // Arrange
        await using var test = await CreateAsync();
        var operations = test.Mail.Operations;

        // Act
        var response = await (request switch
        {
            "empty-move" => operations.PrepareBatchMoveAsync(Alias, "Inbox", [], "archive"),
            "no-destination" => operations.PrepareBatchMoveAsync(Alias, "Inbox", ["m1"], " "),
            "empty-delete" => operations.PrepareBatchDeleteAsync(Alias, "Inbox", []),
            "no-folder" => operations.PrepareFolderDeleteAsync(Alias, "", "Old"),
            "no-approval" => operations.ConfirmReviewAsync(" ", Alias, dryRun: true),
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        });

        // Assert
        using var result = JsonDocument.Parse(response);
        Assert.Equal(expected, result.RootElement.GetProperty("message").GetString());
        Assert.False(result.RootElement.TryGetProperty("operationId", out _));
    }
}
