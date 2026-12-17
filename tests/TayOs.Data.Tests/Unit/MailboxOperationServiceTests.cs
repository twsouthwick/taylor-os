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
    private static readonly Guid Owner = Guid.NewGuid();
    private readonly UnusedDbContextFactory _database = new();
    private readonly MailboxOperationService _operations;

    public MailboxOperationServiceTests() =>
        _operations = new MailboxOperationService(new OwnerScopedDbContextFactory(_database), TimeProvider.System);

    [Fact]
    public async Task IncompleteRequestsAreRejectedBeforeTheDatabaseIsOpened()
    {
        Assert.Equal("At least one messageId is required.", Message(_operations.PrepareBatchMove(Owner, "personal", "Inbox", [], "archive")));
        Assert.Equal("destinationFolderId is required.", Message(_operations.PrepareBatchMove(Owner, "personal", "Inbox", ["m1"], " ")));
        Assert.Equal("At least one messageId is required.", Message(_operations.PrepareBatchDelete(Owner, "personal", "Inbox", [])));
        Assert.Equal("folderId is required.", Message(_operations.PrepareFolderDelete(Owner, "personal", "", "Old")));
        Assert.Equal("operationId is required.", Message(await _operations.ConfirmReviewAsync(Owner, " ", "personal", dryRun: true)));
        Assert.Equal(0, _database.Attempts);
    }

    [Fact]
    public void ACompleteRequestIsPersisted()
    {
        Assert.Throws<InvalidOperationException>(() => _operations.PrepareBatchDelete(Owner, "personal", "Inbox", ["m1"]));
        Assert.Equal(1, _database.Attempts);
    }

    private static string? Message(string response)
    {
        using var json = JsonDocument.Parse(response);
        return json.RootElement.GetProperty("message").GetString();
    }
}
