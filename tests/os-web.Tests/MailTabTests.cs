using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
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
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var ownerId = test.OwnerId;
        var selections = test.Alice.GetRequiredService<IMailboxSelectionStore>();
        await selections.SaveAsync(new MailboxSelectionState { SelectedAlias = "workiq", UpdatedAtUtc = DateTimeOffset.UtcNow }, default);
        var orchestrator = new BlockingOrchestrator();

        await using var context = new BunitContext();
        context.Services.AddSingleton(TestAccountProviders.Settings());
        context.Services.AddSingleton<IAgentOrchestratorService>(orchestrator);
        AddMail(context, test);
        context.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>().AddSharedPaneInputs().AddMailPaneInputs();
        context.Services.AddSingleton(test.Alice.GetRequiredService<IOwnerChanges>());
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, ownerId.ToString()));
        var tab = context.Render<MailTab>(parameters => parameters.Add(p => p.Context, EmptyPaneContext() with { OwnerId = ownerId }));

        // Find and click on the renderer's dispatcher so a concurrent re-render cannot replace the handler.
        async Task<Task> Click(string text)
        {
            Task click = Task.CompletedTask;
            await tab.InvokeAsync(() => { click = tab.FindAll("button").Single(button => button.TextContent == text).ClickAsync(new MouseEventArgs()); });
            return click;
        }

        // Mailbox selection and its jobs are in the Settings view.
        await ClickAsync(tab, () => RailItem(tab, "Settings"));
        tab.WaitForAssertion(() => Assert.False(tab.Find(".settings-view .mailbox-actions button:last-child").HasAttribute("disabled")));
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

        await using var context = new BunitContext();
        context.JSInterop.SetupModule("./_content/TayOs.Panes/pane-layout.js").Setup<bool>("openDetail", _ => true).SetResult(false);
        context.Services.AddSingleton(TestAccountProviders.Settings());
        context.Services.AddSingleton(test.Orchestrator);
        AddMail(context, test);
        context.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>().AddSharedPaneInputs().AddMailPaneInputs();
        context.Services.AddSingleton(test.Alice.GetRequiredService<IOwnerChanges>());
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, test.OwnerId.ToString()));
        var tab = context.Render<MailTab>(parameters => parameters.Add(p => p.Context, EmptyPaneContext() with { OwnerId = test.OwnerId }));

        // The message list shows one folder at a time; the rail counts every folder.
        Task OpenFolder(InboxGroup group) => ClickAsync(tab, () => RailItem(tab, FolderTitle(group)));
        string List(InboxGroup group) => tab.Find($".message-list[data-group={group}]").TextContent;
        int Total() => tab.FindAll(".pane-rail .pane-rail-item__count").Sum(count => int.Parse(count.TextContent));
        AngleSharp.Dom.IElement Action(string text) => tab.FindAll(".pane-detail__actions button").Single(b => b.TextContent.Trim() == text);

        // Mail opens on the whole Inbox, newest first and without triage labels.
        tab.WaitForAssertion(() => Assert.Equal(["Lunch photos", "Weekly newsletter", "Contract to sign"],
            tab.FindAll(".message-row .row-subject").Select(subject => subject.TextContent)));
        Assert.Empty(tab.FindAll(".message-row .row-status"));
        await ClickAsync(tab, () => SectionTab(tab, "Analysis"));
        tab.WaitForAssertion(() => Assert.Contains("Contract to sign", List(InboxGroup.NeedsYou)));
        Assert.Contains("Take action", List(InboxGroup.NeedsYou));
        Assert.Contains("Synced just now", tab.Find(".inbox-mailbox").TextContent);
        await OpenFolder(InboxGroup.SuggestedCleanup);
        tab.WaitForAssertion(() => Assert.Contains("Weekly newsletter", List(InboxGroup.SuggestedCleanup)));
        await OpenFolder(InboxGroup.LeftAlone);
        tab.WaitForAssertion(() => Assert.Contains("Lunch photos", List(InboxGroup.LeftAlone)));

        await OpenFolder(InboxGroup.NeedsYou);
        tab.WaitForAssertion(() => Assert.Contains("Contract to sign", List(InboxGroup.NeedsYou)));
        await ClickAsync(tab, () => tab.FindAll(".message-row").Single(row => row.TextContent.Contains("Contract to sign")));
        await ClickAsync(tab, () => Action("Mark handled"));
        tab.WaitForAssertion(() => Assert.DoesNotContain("Contract to sign", List(InboxGroup.NeedsYou)));
        Assert.Contains("Your mailbox was not changed", tab.Find("[role=status]").TextContent);

        // The reading pane follows the handled message to Left alone, where it can be undone.
        tab.WaitForAssertion(() => Assert.Contains("Left alone · Handled", tab.Find(".pane-detail__meta .status-chip").TextContent));
        await ClickAsync(tab, () => Action("Undo"));
        tab.WaitForAssertion(() => Assert.Contains("Contract to sign", List(InboxGroup.NeedsYou)));

        await tab.Find("input[type=search]").InputAsync(new ChangeEventArgs { Value = "lunch" });
        tab.WaitForAssertion(() => Assert.Equal(1, Total()));
        await tab.Find("input[type=search]").InputAsync(new ChangeEventArgs { Value = "" });
        await tab.Find("input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
        tab.WaitForAssertion(() => Assert.Equal(2, Total()));
        Assert.Empty(test.Provider.AttemptedWrites);
        Assert.Empty(test.Provider.InboxReads);
    }

    [PostgresFact]
    public async Task AFailedInboxReadIsRetriedOnTheNextChangePollEvenIfNothingChanged()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        await test.SeedAsync(test.OwnerId, alias, InboxDatabaseTest.Message("a", "Contract to sign"));

        await using var context = new BunitContext();
        context.Services.AddSingleton(TestAccountProviders.Settings());
        context.Services.AddSingleton(test.Orchestrator);
        var poll = new FakeTimeProvider();
        var changes = new CurrentUserChanges(new OwnerChanges(poll, NullLogger<OwnerChanges>.Instance), TestUsers.User(test.OwnerId));
        AddMail(context, test, changes);
        context.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>().AddSharedPaneInputs().AddMailPaneInputs();
        context.Services.AddSingleton(TimeProvider.System);
        context.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        context.Services.AddSingleton<IOwnerChanges>(changes);
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, test.OwnerId.ToString()));
        test.Faults.Arm(sql => sql.Contains("inbox_sync_states", StringComparison.Ordinal));
        var paneContext = EmptyPaneContext() with { OwnerId = test.OwnerId };
        var tab = context.Render<MailTab>(parameters => parameters.Add(p => p.Context, paneContext));
        tab.WaitForAssertion(() => Assert.Contains("temporarily unavailable", tab.Markup));

        // The pane's change watch polls again after the database recovers, though no job or Inbox change was published.
        poll.Advance(TimeSpan.FromSeconds(5));
        // The unclassified message is in the Inbox, and in Left alone under Analysis.
        tab.WaitForAssertion(() => Assert.Equal("1", RailItem(tab, "Inbox").QuerySelector(".pane-rail-item__count")!.TextContent));
        await ClickAsync(tab, () => SectionTab(tab, "Analysis"));
        tab.WaitForAssertion(() => Assert.Equal("1", RailItem(tab, "Left alone").QuerySelector(".pane-rail-item__count")!.TextContent));
        await ClickAsync(tab, () => RailItem(tab, "Left alone"));
        tab.WaitForAssertion(() => Assert.Contains("Contract to sign", tab.Find(".message-list").TextContent));
        Assert.DoesNotContain("could not be refreshed", tab.Markup);
        Assert.NotEmpty(tab.FindAll(".inbox-mailbox button"));
    }

    // The signed-in owner's mail module services, as the dashboard's pane inputs resolve them, and the user the dashboard
    // cascades, watching changes through the given clock when one is passed.
    private static void AddMail(BunitContext context, InboxDatabaseTest test, IOwnerChanges? changes = null)
    {
        context.Services.AddSingleton(new MailboxToolsFactory(test.Alice.GetRequiredService<IMailboxOperationStore>()));
        context.Services.AddSingleton(test.Alice.GetRequiredService<ICurrentUser>());
        if (changes is null)
            context.Services.AddCascadingValue(_ => test.Alice.GetRequiredService<ITayOsUser>());
        else
            context.CascadeUser(test.OwnerId, changes);
        context.Services.AddSingleton(test.Alice.GetRequiredService<IMailboxSelectionStore>());
        foreach (var service in new[] { typeof(IMailInbox), typeof(IMessageSimilarity), typeof(ICleanupPlans), typeof(ICleanupInstructions),
            typeof(IInboxBriefings), typeof(IInboxTriage), typeof(IMailContentSource), typeof(IMessageDigests), typeof(IMailFolderBrowsing) })
        {
            context.Services.AddSingleton(service, test.Alice.GetRequiredService(service));
        }
    }

    private sealed class BlockingOrchestrator : IAgentOrchestratorService
    {
        public System.Threading.Channels.Channel<PendingRequest> Requests { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<PendingRequest>();

        public Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken cancellationToken = default)
        {
            var pending = new PendingRequest(request);
            Requests.Writer.TryWrite(pending);
            return pending.Result.Task;
        }

        public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkItemProgress>>([]);

        public Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkItemProgress?>(null);

        public Task<bool> CancelAsync(string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<WorkItemProgress?> RetryAsync(string workItemId, CancellationToken cancellationToken = default) =>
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

    // Background loads re-render the pane and retire event handlers, so find the element again if a click lands on a retired one.
    private static async Task ClickAsync(IRenderedComponent<MailTab> tab, Func<AngleSharp.Dom.IElement> find)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await tab.InvokeAsync(() => find().ClickAsync(new MouseEventArgs()));
                return;
            }
            catch (Bunit.Rendering.UnknownEventHandlerIdException) when (attempt < 5)
            {
            }
        }
    }

    private static AngleSharp.Dom.IElement SectionTab(IRenderedComponent<MailTab> tab, string name) =>
        tab.FindAll("nav.mail-section-tabs button").Single(button => button.TextContent.Trim() == name);

    private static AngleSharp.Dom.IElement RailItem(IRenderedComponent<MailTab> tab, string text) =>
        tab.FindAll(".pane-rail .pane-rail-item").Single(item => item.QuerySelector(".pane-rail-item__text")!.TextContent == text);

    private static string FolderTitle(InboxGroup group) => group switch
    {
        InboxGroup.NeedsYou => "Needs you",
        InboxGroup.SuggestedCleanup => "Suggested cleanup",
        _ => "Left alone"
    };

    private static PaneViewContext EmptyPaneContext(IReadOnlyList<WorkItemProgress>? workItems = null) =>
        new(workItems ?? [], null, default, default);
}
