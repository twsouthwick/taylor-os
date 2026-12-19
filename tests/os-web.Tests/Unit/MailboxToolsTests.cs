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

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void AMailboxAliasIsRequired(string? alias) =>
        Assert.Throws<ArgumentException>(() => new MailboxTools(_store, alias!));

    [Fact]
    public async Task PreparedOperationsAreBoundToTheMailbox()
    {
        var tools = new MailboxTools(_store, Alias);
        string[] ids = ["m1", "m2"];

        await tools.PrepareReviewAsync();
        await tools.PrepareBatchMoveAsync(ids, "archive");
        await tools.PrepareBatchDeleteAsync(ids, "Junk");
        await tools.PrepareFolderDeleteAsync("folder-1", "Old");
        await tools.ConfirmReviewAsync("op-1");
        await tools.ConfirmReviewAsync("op-2", dryRun: false);
        await tools.CancelOperationAsync("op-3");

        await _store.Received(1).PrepareReviewAsync(Alias, "Inbox", 10, "review", Arg.Any<CancellationToken>());
        await _store.Received(1).PrepareBatchMoveAsync(Alias, "Inbox", ids, "archive", Arg.Any<CancellationToken>());
        await _store.Received(1).PrepareBatchDeleteAsync(Alias, "Junk", ids, Arg.Any<CancellationToken>());
        await _store.Received(1).PrepareFolderDeleteAsync(Alias, "folder-1", "Old", Arg.Any<CancellationToken>());
        await _store.Received(1).ConfirmReviewAsync("op-1", Alias, true, Arg.Any<CancellationToken>());
        await _store.Received(1).ConfirmReviewAsync("op-2", Alias, false, Arg.Any<CancellationToken>());
        await _store.Received(1).CancelOperationAsync("op-3", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LiveMailboxReadsAndWritesAreUnavailableWithoutReachingTheStore()
    {
        var tools = new MailboxTools(_store, Alias);

        string[] responses =
        [
            await tools.ListMessagesAsync(),
            await tools.SummarizeMessageAsync("m1"),
            await tools.CreateFolderAsync("New"),
            await tools.RenameFolderAsync("folder-1", "Renamed")
        ];

        Assert.All(responses, response =>
        {
            using var json = JsonDocument.Parse(response);
            Assert.Equal("unavailable", json.RootElement.GetProperty("status").GetString());
            Assert.Equal(Alias, json.RootElement.GetProperty("selectedMailbox").GetString());
        });
        Assert.Empty(_store.ReceivedCalls());
    }

    [Fact]
    public async Task SummarizingRequiresAMessageId()
    {
        var tools = new MailboxTools(_store, Alias);

        Assert.Contains("messageId is required", await tools.SummarizeMessageAsync(" "));
        Assert.Contains(Alias, tools.MailboxStatus());
    }
}
