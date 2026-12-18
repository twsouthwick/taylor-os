using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Mail;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class MailTabTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task QueueResultIsDroppedWhenTheMailboxChangedWhileItWasPending()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var dbFactory = database.CreateContextFactory();

        var ownerId = await new AppUserStore(dbFactory, TimeProvider.System).ResolveAsync("https://login.example.test", "alice", null, CancellationToken.None);
        var scopedFactory = new OwnerScopedDbContextFactory(dbFactory);
        var selections = new MailboxSelectionStore(scopedFactory);
        selections.Save(ownerId, new MailboxSelectionState { SelectedAlias = "workiq", UpdatedAtUtc = DateTimeOffset.UtcNow });
        var orchestrator = new BlockingOrchestrator();

        await using var context = new BunitContext();
        context.Services.AddSharedPaneInputs().AddMailPaneInputs();
        context.Services.AddSingleton<IAgentOrchestratorService>(orchestrator);
        context.Services.AddSingleton(new MailboxToolsFactory(new MailboxOperationService(scopedFactory, TimeProvider.System)));
        context.Services.AddSingleton(scopedFactory);
        context.Services.AddSingleton<IMailboxSelectionStore>(selections);
        context.Services.AddSingleton<IInboxStore>(new InboxStore(scopedFactory, TimeProvider.System,
            new ProtectedCache(new EphemeralDataProtectionProvider())));
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, ownerId.ToString()));
        var tab = context.Render<MailTab>(parameters => parameters.Add(p => p.Context, EmptyPaneContext()));
        tab.WaitForAssertion(() => Assert.Empty(tab.FindAll(".inbox-loading")));

        // Find and click on the renderer's dispatcher so a concurrent re-render cannot replace the handler.
        async Task<Task> Click(string text)
        {
            Task click = Task.CompletedTask;
            await tab.InvokeAsync(() => { click = tab.FindAll("button").Single(button => button.TextContent == text).ClickAsync(new MouseEventArgs()); });
            return click;
        }

        var stale = await Click("Sync and classify");
        var staleRequest = await orchestrator.Requests.Reader.ReadAsync();
        Assert.Equal("workiq", staleRequest.Request.ConnectionAlias);
        await await Click("Use personal");
        staleRequest.Complete();
        await stale;
        Assert.Empty(tab.FindAll("[role=status]"));

        var current = await Click("Sync and classify");
        var currentRequest = await orchestrator.Requests.Reader.ReadAsync();
        Assert.Equal("personal", currentRequest.Request.ConnectionAlias);
        currentRequest.Complete();
        await current;
        tab.WaitForAssertion(() => Assert.Contains("Sync and classify mail: Queued", tab.Find("[role=status]").TextContent));
    }

    [PostgresFact]
    public async Task InboxGroupsFiltersAndMarkHandledChangeOnlyTaylorOsState()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        await test.SeedAsync(test.OwnerId, alias,
            InboxDatabaseTest.Message("a", "Contract to sign"),
            InboxDatabaseTest.Message("b", "Weekly newsletter", isRead: true),
            InboxDatabaseTest.Message("c", "Lunch photos"));
        await test.ClassifyAsync(test.OwnerId, alias, ("a", MailCategory.TakeAction, MailSuggestion.Keep),
            ("b", MailCategory.None, MailSuggestion.Archive));

        var scoped = test.Services.GetRequiredService<OwnerScopedDbContextFactory>();
        await using var context = new BunitContext();
        context.Services.AddSharedPaneInputs().AddMailPaneInputs();
        context.Services.AddSingleton(test.Orchestrator);
        context.Services.AddSingleton(new MailboxToolsFactory(new MailboxOperationService(scoped, TimeProvider.System)));
        context.Services.AddSingleton(scoped);
        context.Services.AddSingleton<IMailboxSelectionStore>(new MailboxSelectionStore(scoped));
        context.Services.AddSingleton<IInboxStore>(test.Inbox);
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, test.OwnerId.ToString()));
        var tab = context.Render<MailTab>(parameters => parameters.Add(p => p.Context, EmptyPaneContext()));

        string Group(InboxGroup group) => tab.Find($"[data-group={group}]").TextContent;
        tab.WaitForAssertion(() => Assert.Contains("Contract to sign", Group(InboxGroup.NeedsYou)));
        Assert.Contains("Take action", Group(InboxGroup.NeedsYou));
        Assert.Contains("Weekly newsletter", Group(InboxGroup.SuggestedCleanup));
        Assert.Contains("Lunch photos", Group(InboxGroup.LeftAlone));
        Assert.Contains("Synced just now", tab.Find(".inbox-mailbox").TextContent);

        await tab.FindAll("[data-group=NeedsYou] button").Single(b => b.TextContent.Trim() == "Mark handled").ClickAsync(new MouseEventArgs());
        tab.WaitForAssertion(() => Assert.DoesNotContain("Contract to sign", Group(InboxGroup.NeedsYou)));
        Assert.Contains("Handled", Group(InboxGroup.LeftAlone));
        Assert.Contains("Your mailbox was not changed", tab.Find("[role=status]").TextContent);

        var undo = tab.FindAll("[data-group=LeftAlone] li").Single(li => li.TextContent.Contains("Contract to sign")).QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Undo");
        Assert.Equal("Undo", undo.TextContent.Trim());
        await undo.ClickAsync(new MouseEventArgs());
        tab.WaitForAssertion(() => Assert.Contains("Contract to sign", Group(InboxGroup.NeedsYou)));

        await tab.Find("input[type=search]").InputAsync(new ChangeEventArgs { Value = "lunch" });
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".inbox-message")));
        await tab.Find("input[type=search]").InputAsync(new ChangeEventArgs { Value = "" });
        await tab.Find("input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
        tab.WaitForAssertion(() => Assert.Equal(2, tab.FindAll(".inbox-message").Count));
        Assert.Empty(test.Provider.AttemptedWrites);
        Assert.Empty(test.Provider.InboxReads);
    }

    [PostgresFact]
    public async Task AFailedInboxReadIsRetriedOnTheNextPollEvenIfNoJobChanged()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        await test.SeedAsync(test.OwnerId, alias, InboxDatabaseTest.Message("a", "Contract to sign"));

        var scoped = test.Services.GetRequiredService<OwnerScopedDbContextFactory>();
        await using var context = new BunitContext();
        context.Services.AddSharedPaneInputs().AddMailPaneInputs();
        context.Services.AddSingleton(test.Orchestrator);
        context.Services.AddSingleton(new MailboxToolsFactory(new MailboxOperationService(scoped, TimeProvider.System)));
        context.Services.AddSingleton(scoped);
        context.Services.AddSingleton<IMailboxSelectionStore>(new MailboxSelectionStore(scoped));
        context.Services.AddSingleton<IInboxStore>(test.Inbox);
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, test.OwnerId.ToString()));
        test.Faults.Arm(sql => sql.Contains("inbox_sync_states", StringComparison.Ordinal));
        IReadOnlyList<WorkItemProgress> unchanged = [];
        var paneContext = EmptyPaneContext(unchanged);
        var tab = context.Render<MailTab>(parameters => parameters.Add(p => p.Context, paneContext));
        tab.WaitForAssertion(() => Assert.Contains("temporarily unavailable", tab.Markup));

        // The dashboard polls again with the same (empty) job list after the database recovers.
        tab.Render(parameters => parameters.Add(p => p.Context, paneContext));
        tab.WaitForAssertion(() => Assert.Contains("Contract to sign", tab.Markup));
        Assert.DoesNotContain("could not be refreshed", tab.Markup);
        Assert.NotEmpty(tab.FindAll(".inbox-mailbox button"));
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

    private static PaneViewContext EmptyPaneContext(IReadOnlyList<WorkItemProgress>? workItems = null) =>
        new(workItems ?? [], null, default, default);
}
