using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

/// <summary>The mail module's owner-scoped state and its reaction to a reconnect, through <c>AddMail()</c>.</summary>
[Collection(AppHostCollection.Name)]
public sealed class MailModuleTests(PostgresFixture postgres)
{
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheOwnerCanUseAnApprovalAndCancellationOrReconnectRevokesIt(bool reconnect)
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (aliceMail, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        var (bobMail, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "bob", cleanup: true);
        var aliceOps = test.Alice.Mail.Operations;
        var bobOps = test.Bob.Mail.Operations;
        var prepared = Read(await aliceOps.PrepareReviewAsync(aliceMail, "Inbox", 2), "operationId");
        var bobApproval = Read(await bobOps.PrepareReviewAsync(bobMail, "Inbox", 1), "operationId");
        var accounts = test.Alice.AccountConnections();
        var target = await accounts.GetReconnectTargetAsync(ConnectedAccountProviders.Google, aliceMail, default);
        var profile = new ProviderAccount("alice", "alice@example.test");
        var clock = test.Services.GetRequiredService<TimeProvider>();
        var tokens = new DelegatedTokens("synthetic-access-alice", "synthetic-refresh", clock.GetUtcNow().AddHours(1),
            InboxDatabaseTest.GoogleClientId);
        await test.Alice.Mail.Selection.SaveAsync(new MailboxSelectionState
            { SelectedAlias = aliceMail, Provider = ConnectedAccountProviders.Google, UpdatedAtUtc = clock.GetUtcNow() }, default);
        await test.Bob.Mail.Selection.SaveAsync(new MailboxSelectionState
            { SelectedAlias = bobMail, Provider = ConnectedAccountProviders.Google, UpdatedAtUtc = clock.GetUtcNow() }, default);

        // Act
        var bobPrepare = Read(await bobOps.PrepareReviewAsync(aliceMail, "Inbox", 2), "status");
        var bobConfirm = Read(await bobOps.ConfirmReviewAsync(prepared, aliceMail, dryRun: true), "status");
        var bobCancel = Read(await bobOps.CancelOperationAsync(prepared), "status");
        var dryRun = Read(await aliceOps.ConfirmReviewAsync(prepared, aliceMail, dryRun: true), "status");
        var status = reconnect
            ? await accounts.SaveAsync(ConnectedAccountProviders.Google, target, profile, tokens, default, MailAccountAccess.Read)
            : Read(await aliceOps.CancelOperationAsync(prepared), "status");
        var confirmAfter = Read(await aliceOps.ConfirmReviewAsync(prepared, aliceMail, dryRun: false), "status");

        // Assert
        Assert.Equal(("mailbox-not-found", "not-found", "not-found"), (bobPrepare, bobConfirm, bobCancel));
        Assert.Equal("confirmed-dry-run", dryRun);
        Assert.Equal(reconnect ? "reconnected" : "canceled", status);
        if (reconnect)
            Assert.Equal(MailAccountAccess.Read, (await accounts.GetGrantAsync(aliceMail, default))!.Access);
        Assert.Equal("not-found", confirmAfter);
        Assert.Equal("confirmed-dry-run", Read(await bobOps.ConfirmReviewAsync(bobApproval, bobMail, dryRun: true), "status"));
        Assert.Empty(test.Provider.AttemptedWrites);
        Assert.Equal(aliceMail, (await test.Alice.Mail.Selection.LoadAsync(default)).SelectedAlias);
        Assert.Equal(bobMail, (await test.Bob.Mail.Selection.LoadAsync(default)).SelectedAlias);
    }

    [PostgresFact]
    public async Task VectorsFollowContentAndStayWithTheirOwnerAndMailbox()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services =>
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new SubjectEmbeddings()));
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var (otherAlias, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "bob");
        await test.SeedAsync(test.OwnerId, alias, InboxDatabaseTest.Message("a", "Invoice"), InboxDatabaseTest.Message("b", "Invoice copy"));
        var aliceIndexed = await EmbedAsync(test, test.OwnerId);
        await test.SeedAsync(test.OtherOwnerId, otherAlias, InboxDatabaseTest.Message("a", "Invoice"));
        var bobIndexed = await EmbedAsync(test, test.OtherOwnerId);
        var similarity = test.Alice.Mail.Similarity;

        // Act
        var similar = await similarity.FindSimilarMessagesAsync(alias, "a", 10, default);
        var otherMailbox = await similarity.FindSimilarMessagesAsync(otherAlias, "a", 10, default);
        var otherOwner = await test.Bob.Mail.Similarity.FindSimilarMessagesAsync(alias, "a", 10, default);
        // Until changed content is embedded again, its old vector neither searches nor matches.
        test.Provider.Deliver(mailbox, InboxDatabaseTest.Message("a", "Revised invoice"));
        await test.SyncAsync(test.OwnerId, alias);
        var beforeReindex = await similarity.FindSimilarMessagesAsync(alias, "b", 10, default);
        var reindexed = await EmbedAsync(test, test.OwnerId);
        var afterReindex = await similarity.FindSimilarMessagesAsync(alias, "b", 10, default);
        // A message that leaves the Inbox takes its vector with it.
        test.Provider.RemoveFromInbox(mailbox, "b");
        await test.SyncAsync(test.OwnerId, alias);
        var afterRemoval = await EmbedAsync(test, test.OwnerId);
        var removed = await similarity.FindSimilarMessagesAsync(alias, "a", 10, default);

        // Assert
        Assert.True(similarity.Enabled);
        Assert.Equal(("2 messages indexed", "1 messages indexed"), (aliceIndexed, bobIndexed));
        var match = Assert.Single(similar);
        Assert.Equal(("b", "Invoice copy"), (match.MessageId, match.Subject));
        Assert.InRange(match.Similarity, 0, 1);
        Assert.Empty(otherMailbox);
        Assert.Empty(otherOwner);
        Assert.Empty(beforeReindex);
        Assert.Equal("1 messages indexed", reindexed);
        Assert.Equal("a", Assert.Single(afterReindex).MessageId);
        Assert.Equal("0 messages indexed", afterRemoval);
        Assert.Empty(removed);
    }

    /// <summary>Runs the semantic index job that the owner's last sync queued, and returns its summary.</summary>
    private static async Task<string> EmbedAsync(InboxDatabaseTest test, Guid owner)
    {
        var jobs = await test.For(owner).Jobs.GetAllAsync();
        var queued = Assert.Single(jobs, job => job.Kind == MailJobKinds.EmbedMessages && job.Status == WorkItemStatus.Queued);
        var outcome = await test.RunAsync(Guid.Parse(queued.Id));
        return Assert.Single(outcome.Result.Summaries).Value;
    }

    private static string Read(string json, string property) =>
        JsonDocument.Parse(json).RootElement.GetProperty(property).GetString()!;

    /// <summary>Embeds invoices close together and anything else far from them, in the indexed 1536-dimension size.</summary>
    private sealed class SubjectEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
    {
        private const int Dimensions = 1536;
        private readonly EmbeddingGeneratorMetadata _metadata = new("synthetic", null, "synthetic-embeddings", Dimensions);

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(value =>
            {
                var vector = new float[Dimensions];
                vector[value.Contains("invoice", StringComparison.OrdinalIgnoreCase) ? 0 : 1] = 1;
                vector[2 + value.Length % (Dimensions - 2)] = 0.25f;
                return new Embedding<float>(vector);
            })));

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata : null;

        public void Dispose()
        {
        }
    }
}
