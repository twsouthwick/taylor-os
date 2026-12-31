using System.Text.Json;
using NSubstitute;
using TayOs.Components.Panes.Mail;
using TayOs.Data;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class MailboxToolsTests
{
    private const string Alias = "personal";
    private readonly IMailboxOperationStore _store = Substitute.For<IMailboxOperationStore>();

    private static readonly string[] Ids = ["m1", "m2"];

    private static readonly Dictionary<string, Func<MailboxTools, Task<string>>> LiveOperations = new()
    {
        ["list-messages"] = tools => tools.ListMessagesAsync(),
        ["summarize-message"] = tools => tools.SummarizeMessageAsync("m1"),
        ["create-folder"] = tools => tools.CreateFolderAsync("New"),
        ["rename-folder"] = tools => tools.RenameFolderAsync("folder-1", "Renamed"),
    };

    public static TheoryData<string> LiveOperationNames => [.. LiveOperations.Keys];

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void AMailboxAliasIsRequired(string? alias)
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentException>(() => new MailboxTools(_store, alias!));
    }

    [Fact]
    public async Task PreparingAReviewIsBoundToTheMailbox()
    {
        // Arrange
        var tools = new MailboxTools(_store, Alias);

        // Act
        await tools.PrepareReviewAsync();

        // Assert
        await _store.Received(1).PrepareReviewAsync(Alias, "Inbox", 10, "review", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PreparingABatchMoveIsBoundToTheMailbox()
    {
        // Arrange
        var tools = new MailboxTools(_store, Alias);

        // Act
        await tools.PrepareBatchMoveAsync(Ids, "archive");

        // Assert
        await _store.Received(1).PrepareBatchMoveAsync(Alias, "Inbox", Ids, "archive", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PreparingABatchDeleteIsBoundToTheMailbox()
    {
        // Arrange
        var tools = new MailboxTools(_store, Alias);

        // Act
        await tools.PrepareBatchDeleteAsync(Ids, "Junk");

        // Assert
        await _store.Received(1).PrepareBatchDeleteAsync(Alias, "Junk", Ids, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PreparingAFolderDeleteIsBoundToTheMailbox()
    {
        // Arrange
        var tools = new MailboxTools(_store, Alias);

        // Act
        await tools.PrepareFolderDeleteAsync("folder-1", "Old");

        // Assert
        await _store.Received(1).PrepareFolderDeleteAsync(Alias, "folder-1", "Old", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConfirmingAReviewIsADryRunByDefault()
    {
        // Arrange
        var tools = new MailboxTools(_store, Alias);

        // Act
        await tools.ConfirmReviewAsync("op-1");

        // Assert
        await _store.Received(1).ConfirmReviewAsync("op-1", Alias, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConfirmingAReviewWithoutADryRunIsBoundToTheMailbox()
    {
        // Arrange
        var tools = new MailboxTools(_store, Alias);

        // Act
        await tools.ConfirmReviewAsync("op-2", dryRun: false);

        // Assert
        await _store.Received(1).ConfirmReviewAsync("op-2", Alias, false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CancellingAnOperationReachesTheStore()
    {
        // Arrange
        var tools = new MailboxTools(_store, Alias);

        // Act
        await tools.CancelOperationAsync("op-3");

        // Assert
        await _store.Received(1).CancelOperationAsync("op-3", Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(LiveOperationNames))]
    public async Task LiveMailboxReadsAndWritesAreUnavailableWithoutReachingTheStore(string operation)
    {
        // Arrange
        var tools = new MailboxTools(_store, Alias);

        // Act
        var response = await LiveOperations[operation](tools);

        // Assert
        using var json = JsonDocument.Parse(response);
        Assert.Equal("unavailable", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(Alias, json.RootElement.GetProperty("selectedMailbox").GetString());
        Assert.Empty(_store.ReceivedCalls());
    }

    [Fact]
    public async Task SummarizingRequiresAMessageId()
    {
        // Arrange
        var tools = new MailboxTools(_store, Alias);

        // Act
        var response = await tools.SummarizeMessageAsync(" ");

        // Assert
        Assert.Contains("messageId is required", response);
    }

    [Fact]
    public void TheMailboxStatusNamesTheSelectedMailbox()
    {
        // Arrange
        var tools = new MailboxTools(_store, Alias);

        // Act
        var status = tools.MailboxStatus();

        // Assert
        Assert.Contains(Alias, status);
    }
}
