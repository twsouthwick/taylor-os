using System.Text.Json;
using TayOs.Data;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// Database-free input checks. Expiry, mailbox binding, reconnects and owner isolation run against PostgreSQL in
/// <c>TayOs.Data.IntegrationTests</c>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MailboxOperationServiceTests
{
    private readonly UnusedDbContextFactory _database = new();
    private readonly MailboxOperationService _operations;

    public MailboxOperationServiceTests()
    {
        var user = new DataTestCurrentUser(Guid.NewGuid());
        _operations = new MailboxOperationService(new UserDbContextFactory(user, _database), user, TimeProvider.System);
    }

    [Fact]
    public async Task IncompleteRequestsAreRejectedBeforeTheDatabaseIsOpened()
    {
        Assert.Equal("At least one messageId is required.", Message(await _operations.PrepareBatchMoveAsync("personal", "Inbox", [], "archive")));
        Assert.Equal("destinationFolderId is required.", Message(await _operations.PrepareBatchMoveAsync("personal", "Inbox", ["m1"], " ")));
        Assert.Equal("At least one messageId is required.", Message(await _operations.PrepareBatchDeleteAsync("personal", "Inbox", [])));
        Assert.Equal("folderId is required.", Message(await _operations.PrepareFolderDeleteAsync("personal", "", "Old")));
        Assert.Equal("operationId is required.", Message(await _operations.ConfirmReviewAsync(" ", "personal", dryRun: true)));
        Assert.Equal(0, _database.Attempts);
    }

    [Fact]
    public async Task ACompleteRequestIsPersisted()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _operations.PrepareBatchDeleteAsync("personal", "Inbox", ["m1"]));
        Assert.Equal(1, _database.Attempts);
    }

    private static string? Message(string response)
    {
        using var json = JsonDocument.Parse(response);
        return json.RootElement.GetProperty("message").GetString();
    }
}
