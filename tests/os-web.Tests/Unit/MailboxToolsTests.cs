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
    private readonly Guid _owner = Guid.NewGuid();
    private readonly IMailboxOperationStore _store = Substitute.For<IMailboxOperationStore>();

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void AMailboxAliasIsRequired(string? alias) =>
        Assert.Throws<ArgumentException>(() => new MailboxTools(_store, _owner, alias!));

    [Fact]
    public async Task PreparedOperationsAreBoundToTheOwnerAndMailbox()
    {
        var tools = new MailboxTools(_store, _owner, Alias);
        string[] ids = ["m1", "m2"];

        tools.PrepareReview();
        tools.PrepareBatchMove(ids, "archive");
        tools.PrepareBatchDelete(ids, "Junk");
        tools.PrepareFolderDelete("folder-1", "Old");
        await tools.ConfirmReviewAsync("op-1");
        await tools.ConfirmReviewAsync("op-2", dryRun: false);
        tools.CancelOperation("op-3");

        _store.Received(1).PrepareReview(_owner, Alias, "Inbox", 10, "review");
        _store.Received(1).PrepareBatchMove(_owner, Alias, "Inbox", ids, "archive");
        _store.Received(1).PrepareBatchDelete(_owner, Alias, "Junk", ids);
        _store.Received(1).PrepareFolderDelete(_owner, Alias, "folder-1", "Old");
        await _store.Received(1).ConfirmReviewAsync(_owner, "op-1", Alias, true, Arg.Any<CancellationToken>());
        await _store.Received(1).ConfirmReviewAsync(_owner, "op-2", Alias, false, Arg.Any<CancellationToken>());
        _store.Received(1).CancelOperation(_owner, "op-3");
    }

    [Fact]
    public async Task LiveMailboxReadsAndWritesAreUnavailableWithoutReachingTheStore()
    {
        var tools = new MailboxTools(_store, _owner, Alias);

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
        var tools = new MailboxTools(_store, _owner, Alias);

        Assert.Contains("messageId is required", await tools.SummarizeMessageAsync(" "));
        Assert.Contains(Alias, tools.MailboxStatus());
    }
}
