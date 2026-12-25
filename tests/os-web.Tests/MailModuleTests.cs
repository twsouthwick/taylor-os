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
    [PostgresFact]
    public async Task IncompleteMailboxOperationsAreRejectedWithoutBeingPrepared()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var operations = test.Alice.GetRequiredService<ITayOsUser>().Mail.Operations;

        Assert.Equal("At least one messageId is required.", Read(await operations.PrepareBatchMoveAsync(alias, "Inbox", [], "archive"), "message"));
        Assert.Equal("destinationFolderId is required.", Read(await operations.PrepareBatchMoveAsync(alias, "Inbox", ["m1"], " "), "message"));
        Assert.Equal("At least one messageId is required.", Read(await operations.PrepareBatchDeleteAsync(alias, "Inbox", []), "message"));
        Assert.Equal("folderId is required.", Read(await operations.PrepareFolderDeleteAsync(alias, "", "Old"), "message"));
        Assert.Equal("operationId is required.", Read(await operations.ConfirmReviewAsync(" ", alias, dryRun: true), "message"));
        await using var db = test.Factory.CreateDbContext();
        Assert.Equal(0, Assert.Single(await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM mail.prepared_mailbox_operations""").ToListAsync()));
    }

    [PostgresFact]
    public async Task MailboxSelectionAndPreparedOperationsStayWithTheirOwner()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (aliceMail, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var (bobMail, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "bob");
        var aliceOps = test.Alice.GetRequiredService<ITayOsUser>().Mail.Operations;
        var bobOps = test.Bob.GetRequiredService<ITayOsUser>().Mail.Operations;

        var prepared = Read(await aliceOps.PrepareReviewAsync(aliceMail, "Inbox", 2), "operationId");
        Assert.Equal("mailbox-not-found", Read(await bobOps.PrepareReviewAsync(aliceMail, "Inbox", 2), "status"));
        // A guessed operation ID is invisible to another owner.
        Assert.Equal("not-found", Read(await bobOps.ConfirmReviewAsync(prepared, aliceMail, dryRun: true), "status"));
        Assert.Equal("not-found", Read(await bobOps.CancelOperationAsync(prepared), "status"));
        Assert.Equal("confirmed-dry-run", Read(await aliceOps.ConfirmReviewAsync(prepared, aliceMail, dryRun: true), "status"));
        Assert.Equal("canceled", Read(await aliceOps.CancelOperationAsync(prepared), "status"));
        Assert.Equal("not-found", Read(await aliceOps.ConfirmReviewAsync(prepared, aliceMail, dryRun: false), "status"));

        var now = DateTimeOffset.UtcNow;
        await test.Alice.GetRequiredService<ITayOsUser>().Mail.Selection.SaveAsync(
            new MailboxSelectionState { SelectedAlias = aliceMail, Provider = ConnectedAccountProviders.Google, UpdatedAtUtc = now }, default);
        await test.Bob.GetRequiredService<ITayOsUser>().Mail.Selection.SaveAsync(
            new MailboxSelectionState { SelectedAlias = bobMail, Provider = ConnectedAccountProviders.Google, UpdatedAtUtc = now }, default);
        Assert.Equal(aliceMail, (await test.Alice.GetRequiredService<ITayOsUser>().Mail.Selection.LoadAsync(default)).SelectedAlias);
        Assert.Equal(bobMail, (await test.Bob.GetRequiredService<ITayOsUser>().Mail.Selection.LoadAsync(default)).SelectedAlias);
    }

    [PostgresFact]
    public async Task RemovingMoveAccessRevokesPreparedOperationsWithoutAffectingOtherOwners()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        var (otherAlias, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "bob", cleanup: true);
        Assert.NotNull(await MoveFeatureAsync(test, alias));
        var operations = test.Alice.GetRequiredService<ITayOsUser>().Mail.Operations;
        var prepared = Read(await operations.PrepareReviewAsync(alias, "Inbox", 1), "operationId");

        var accounts = test.Alice.GetRequiredService<AccountConnections>();
        var target = await accounts.GetReconnectTargetAsync(ConnectedAccountProviders.Google, alias, default);
        var profile = new ProviderAccount("alice", "alice@example.test");
        var tokens = new DelegatedTokens("synthetic-access-alice", "synthetic-refresh", DateTimeOffset.UtcNow.AddHours(1),
            InboxDatabaseTest.GoogleClientId);
        Assert.Equal("connection-changed", await test.Bob.GetRequiredService<AccountConnections>()
            .SaveAsync(ConnectedAccountProviders.Google, target, profile, tokens, default, ConnectedAccountAccess.MailRead));
        Assert.Equal("reconnected", await accounts.SaveAsync(ConnectedAccountProviders.Google, target, profile, tokens, default,
            ConnectedAccountAccess.MailRead));
        Assert.Equal(ConnectedAccountAccess.MailRead, (await accounts.GetGrantAsync(alias, default))!.Access);
        Assert.Null(await MoveFeatureAsync(test, alias));
        Assert.Equal("not-found", Read(await operations.ConfirmReviewAsync(prepared, alias, dryRun: true), "status"));
        Assert.NotNull((await test.Bob.GetRequiredService<ITayOsUser>().ReadAccountAsync(otherAlias, default))?.Cleanup);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task CleanupIsConfirmedOnlyFromTheOwnersCompletedPreview()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
        var preview = await test.Orchestrator.QueueAsync(new TabWorkRequest("preview", "mail", "Prepare cleanup preview",
            Kind: MailJobKinds.BuildCleanupPreview, ConnectionAlias: alias));
        TabWorkRequest Confirm(Guid previewId) => new("confirm", "mail", "Apply cleanup", Kind: MailJobKinds.ApplyCleanupPlan,
            ConnectionAlias: alias, PreviewJobId: previewId, ConfirmationDigest: "digest");

        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(Confirm(Guid.Parse(preview.Id))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(Confirm(Guid.NewGuid())));
        await test.RunAsync(Guid.Parse(preview.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            test.Bob.GetRequiredService<ITayOsUser>().Jobs.QueueAsync(Confirm(Guid.Parse(preview.Id))));
        // A completed preview alone isn't enough: the owner confirms the digest of its saved plan.
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(Confirm(Guid.Parse(preview.Id))));
        Assert.DoesNotContain(await test.Orchestrator.GetAllAsync(), job => job.Kind == MailJobKinds.ApplyCleanupPlan);
    }

    [PostgresFact]
    public async Task VectorsFollowContentAndStayWithTheirOwnerAndMailbox()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services =>
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new SubjectEmbeddings()));
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var (otherAlias, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "bob");
        await test.SeedAsync(test.OwnerId, alias, InboxDatabaseTest.Message("a", "Invoice"), InboxDatabaseTest.Message("b", "Invoice copy"));
        Assert.Equal("2 messages indexed", await EmbedAsync(test, test.OwnerId));
        await test.SeedAsync(test.OtherOwnerId, otherAlias, InboxDatabaseTest.Message("a", "Invoice"));
        Assert.Equal("1 messages indexed", await EmbedAsync(test, test.OtherOwnerId));
        var similarity = test.Alice.GetRequiredService<ITayOsUser>().Mail.Similarity;

        Assert.True(similarity.Enabled);
        var similar = Assert.Single(await similarity.FindSimilarMessagesAsync(alias, "a", 10, default));
        Assert.Equal(("b", "Invoice copy"), (similar.MessageId, similar.Subject));
        Assert.InRange(similar.Similarity, 0, 1);
        Assert.Empty(await similarity.FindSimilarMessagesAsync(otherAlias, "a", 10, default));
        Assert.Empty(await test.Bob.GetRequiredService<ITayOsUser>().Mail.Similarity.FindSimilarMessagesAsync(alias, "a", 10, default));

        // Until changed content is embedded again, its old vector neither searches nor matches.
        test.Provider.Deliver(mailbox, InboxDatabaseTest.Message("a", "Revised invoice"));
        await test.SyncAsync(test.OwnerId, alias);
        Assert.Empty(await similarity.FindSimilarMessagesAsync(alias, "b", 10, default));
        Assert.Equal("1 messages indexed", await EmbedAsync(test, test.OwnerId));
        Assert.Equal("a", Assert.Single(await similarity.FindSimilarMessagesAsync(alias, "b", 10, default)).MessageId);

        // A message that leaves the Inbox takes its vector with it.
        test.Provider.RemoveFromInbox(mailbox, "b");
        await test.SyncAsync(test.OwnerId, alias);
        Assert.Equal("0 messages indexed", await EmbedAsync(test, test.OwnerId));
        Assert.Empty(await similarity.FindSimilarMessagesAsync(alias, "a", 10, default));
    }

    /// <summary>Runs the semantic index job that the owner's last sync queued, and returns its summary.</summary>
    private static async Task<string> EmbedAsync(InboxDatabaseTest test, Guid owner)
    {
        var jobs = await test.For(owner).GetRequiredService<ITayOsUser>().Jobs.GetAllAsync();
        var queued = Assert.Single(jobs, job => job.Kind == MailJobKinds.EmbedMessages && job.Status == WorkItemStatus.Queued);
        var outcome = await test.RunAsync(Guid.Parse(queued.Id));
        return Assert.Single(outcome.Result.Summaries).Value;
    }

    private static async Task<IMailMoveFeature?> MoveFeatureAsync(InboxDatabaseTest test, string alias) =>
        (await test.Alice.GetRequiredService<ITayOsUser>().ReadAccountAsync(alias, default))?.Features.Get<IMailMoveFeature>();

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
