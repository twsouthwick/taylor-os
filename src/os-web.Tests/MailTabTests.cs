using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Components;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

public sealed class MailTabTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task QueueResultIsDroppedWhenTheMailboxChangedWhileItWasPending()
    {
        await using var database = await PostgresTestDatabase.CreateAppMigratedAsync();
        var dbFactory = database.CreateContextFactory();

        var ownerId = await new AppUserStore(dbFactory).ResolveAsync("https://login.example.test", "alice", null, CancellationToken.None);
        var scopedFactory = new OwnerScopedDbContextFactory(dbFactory);
        var selections = new MailboxSelectionStore(scopedFactory);
        selections.Save(ownerId, new MailboxSelectionState { SelectedAlias = "workiq", UpdatedAtUtc = DateTimeOffset.UtcNow });
        var orchestrator = new BlockingOrchestrator();

        await using var context = new BunitContext();
        context.Services.AddSingleton<IAgentOrchestratorService>(orchestrator);
        context.Services.AddSingleton(new MailboxToolsFactory(new MailboxOperationService(scopedFactory)));
        context.Services.AddSingleton(selections);
        context.Services.AddSingleton(new InboxStore(scopedFactory, TimeProvider.System));
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, ownerId.ToString()));
        var tab = context.Render<MailTab>();
        tab.WaitForAssertion(() => Assert.Empty(tab.FindAll(".inbox-loading")));

        // Find and click on the renderer's dispatcher so a concurrent re-render cannot replace the handler.
        async Task<Task> Click(string text)
        {
            Task click = Task.CompletedTask;
            await tab.InvokeAsync(() => { click = tab.FindAll("button").Single(button => button.TextContent == text).ClickAsync(new MouseEventArgs()); });
            return click;
        }

        var stale = await Click("Classify sample mail");
        var staleRequest = await orchestrator.Requests.Reader.ReadAsync();
        Assert.Equal("workiq", staleRequest.Request.ConnectionAlias);
        await await Click("Use personal");
        staleRequest.Complete();
        await stale;
        Assert.Empty(tab.FindAll("[role=status]"));

        var current = await Click("Classify sample mail");
        var currentRequest = await orchestrator.Requests.Reader.ReadAsync();
        Assert.Equal("personal", currentRequest.Request.ConnectionAlias);
        currentRequest.Complete();
        await current;
        tab.WaitForAssertion(() => Assert.Contains("Classify sample mail: Queued", tab.Find("[role=status]").TextContent));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InboxGroupsFiltersAndMarkHandledChangeOnlyTaylorOsState()
    {
        await using var test = await InboxSyncTests.InboxTest.CreateAsync(startWorker: false);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        await test.Inbox.ApplyAsync(test.OwnerId, alias, new InboxSyncBatch(
        [
            InboxSyncTests.Message("a", "Contract to sign"),
            InboxSyncTests.Message("b", "Weekly newsletter", isRead: true),
            InboxSyncTests.Message("c", "Lunch photos")
        ], [], true, "cursor", false), default);
        var candidates = await test.Inbox.GetUnclassifiedAsync(test.OwnerId, alias, 10, default);
        await test.Inbox.SaveClassificationsAsync(test.OwnerId, candidates,
        [
            new MessageClassification(candidates.Single(c => c.MessageId == "a").Ref, MessageAttention.TakeAction, CleanupSuggestion.Keep, "Needs a signature."),
            new MessageClassification(candidates.Single(c => c.MessageId == "b").Ref, MessageAttention.None, CleanupSuggestion.Archive, "Bulk mail.")
        ], default);

        var scoped = test.Services.GetRequiredService<OwnerScopedDbContextFactory>();
        await using var context = new BunitContext();
        context.Services.AddSingleton(test.Orchestrator);
        context.Services.AddSingleton(new MailboxToolsFactory(new MailboxOperationService(scoped)));
        context.Services.AddSingleton(new MailboxSelectionStore(scoped));
        context.Services.AddSingleton(test.Inbox);
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, test.OwnerId.ToString()));
        var tab = context.Render<MailTab>();

        string Group(InboxGroup group) => tab.Find($"[data-group={group}]").TextContent;
        tab.WaitForAssertion(() => Assert.Contains("Contract to sign", Group(InboxGroup.NeedsYou)));
        Assert.Contains("Take action", Group(InboxGroup.NeedsYou));
        Assert.Contains("Weekly newsletter", Group(InboxGroup.SuggestedCleanup));
        Assert.Contains("Lunch photos", Group(InboxGroup.LeftAlone));
        Assert.Contains("Synced just now", tab.Find(".inbox-mailbox").TextContent);

        await tab.Find("[data-group=NeedsYou] button").ClickAsync(new MouseEventArgs());
        tab.WaitForAssertion(() => Assert.DoesNotContain("Contract to sign", Group(InboxGroup.NeedsYou)));
        Assert.Contains("Handled", Group(InboxGroup.LeftAlone));
        Assert.Contains("Your mailbox was not changed", tab.Find("[role=status]").TextContent);

        var undo = tab.FindAll("[data-group=LeftAlone] li").Single(li => li.TextContent.Contains("Contract to sign")).QuerySelector("button")!;
        Assert.Equal("Undo", undo.TextContent.Trim());
        await undo.ClickAsync(new MouseEventArgs());
        tab.WaitForAssertion(() => Assert.Contains("Contract to sign", Group(InboxGroup.NeedsYou)));

        await tab.Find("input[type=search]").InputAsync(new ChangeEventArgs { Value = "lunch" });
        Assert.Single(tab.FindAll(".inbox-message"));
        await tab.Find("input[type=search]").InputAsync(new ChangeEventArgs { Value = "" });
        await tab.Find("input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
        Assert.Equal(2, tab.FindAll(".inbox-message").Count);
        Assert.Empty(test.Provider.AttemptedWrites);
        Assert.Empty(test.Provider.InboxReads);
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
