using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Components;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

public sealed class MailTabTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task QueueResultIsDroppedWhenTheMailboxChangedWhileItWasPending()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var dbFactory = database.CreateContextFactory();
        await using (var db = dbFactory.CreateDbContext())
        {
            await EnsureCreatedDatabaseUpgrader.MigrateAsync(db, NullLogger.Instance);
        }

        var ownerId = await new AppUserStore(dbFactory).ResolveAsync("https://login.example.test", "alice", null, CancellationToken.None);
        var scopedFactory = new OwnerScopedDbContextFactory(dbFactory);
        var selections = new MailboxSelectionStore(scopedFactory);
        selections.Save(ownerId, new MailboxSelectionState { SelectedAlias = "workiq", UpdatedAtUtc = DateTimeOffset.UtcNow });
        var auth = new MailboxAuthService(new Microsoft.Extensions.Configuration.ConfigurationManager());
        var orchestrator = new BlockingOrchestrator();

        await using var context = new BunitContext();
        context.Services.AddSingleton<IAgentOrchestratorService>(orchestrator);
        context.Services.AddSingleton(new MailboxToolsFactory(auth, new MailboxOperationService(auth, scopedFactory)));
        context.Services.AddSingleton(selections);
        context.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, ownerId.ToString()));
        var tab = context.Render<MailTab>();

        var stale = tab.FindAll("button").Single(button => button.TextContent == "Sync and classify").ClickAsync(new MouseEventArgs());
        var staleRequest = await orchestrator.Requests.Reader.ReadAsync();
        Assert.Equal("workiq", staleRequest.Request.ConnectionAlias);
        await tab.FindAll("button").Single(button => button.TextContent == "Use personal").ClickAsync(new MouseEventArgs());
        staleRequest.Complete();
        await stale;
        Assert.Empty(tab.FindAll("[role=status]"));

        var current = tab.FindAll("button").Single(button => button.TextContent == "Sync and classify").ClickAsync(new MouseEventArgs());
        var currentRequest = await orchestrator.Requests.Reader.ReadAsync();
        Assert.Equal("personal", currentRequest.Request.ConnectionAlias);
        currentRequest.Complete();
        await current;
        tab.WaitForAssertion(() => Assert.Contains("Sync and classify mail: Queued", tab.Find("[role=status]").TextContent));
    }

    private sealed class BlockingOrchestrator : IAgentOrchestratorService
    {
        public System.Threading.Channels.Channel<PendingRequest> Requests { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<PendingRequest>();

        public Task<WorkItemProgress> QueueAsync(Guid ownerId, TabWorkRequest request, CancellationToken cancellationToken = default)
        {
            var pending = new PendingRequest(request);
            Requests.Writer.TryWrite(pending);
            return pending.Result.Task;
        }

        public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(Guid ownerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkItemProgress>>([]);

        public Task<WorkItemProgress?> GetByIdAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkItemProgress?>(null);

        public Task<bool> CancelAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<WorkItemProgress?> RetryAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkItemProgress?>(null);
    }

    private sealed class PendingRequest(TabWorkRequest request)
    {
        public TabWorkRequest Request { get; } = request;

        public TaskCompletionSource<WorkItemProgress> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete() => Result.SetResult(new WorkItemProgress(
            Request.Id, Request.Source, Request.Title, WorkItemStatus.Queued, 0, "Queued", DateTimeOffset.UtcNow, [], [],
            Request.Kind, Request.ConnectionAlias));
    }
}
