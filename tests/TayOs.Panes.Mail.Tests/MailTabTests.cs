using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Mail;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Mail.Tests;

[Trait("Category", "Unit")]
public sealed class MailTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly PaneInboxMailbox Gmail = new("gmail-1", "Alice Gmail", "Gmail", Now.AddMinutes(-5), null, false, false);

    [Fact]
    public async Task InboxRendersGroupsAndMarkHandledChangesOnlyTaylorOsState()
    {
        var inbox = new FakeInbox(Overview(
            (PaneInboxGroup.NeedsYou, [Message("a", "Contract to sign", "Take action")]),
            (PaneInboxGroup.SuggestedCleanup, [Message("b", "Weekly newsletter", "Archive")]),
            (PaneInboxGroup.LeftAlone, [Message("c", "Lunch photos", "Left alone")])));
        await using var context = CreateContext(inbox);

        var tab = Render(context);

        Assert.Contains("Contract to sign", Group(tab, PaneInboxGroup.NeedsYou));
        Assert.Contains("Weekly newsletter", Group(tab, PaneInboxGroup.SuggestedCleanup));
        Assert.Contains("Lunch photos", Group(tab, PaneInboxGroup.LeftAlone));
        Assert.Contains("Synced 5 min ago", tab.Find(".inbox-mailbox").TextContent);
        Assert.Equal("1 need you", tab.Find("#inbox-heading + .pill").TextContent);

        await tab.InvokeAsync(() => GroupButton(tab, PaneInboxGroup.NeedsYou, "Mark handled").Click());

        Assert.Equal((OwnerId, "gmail-1", "a", true), Assert.Single(inbox.Handled));
        Assert.Equal(2, inbox.Queries.Count);
        Assert.Contains("Your mailbox was not changed", tab.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task ASelectedMessageIsSummarizedThroughTheOrchestratorAndItsResultShownInline()
    {
        var orchestrator = new FakeOrchestrator();
        var inbox = new FakeInbox(Overview((PaneInboxGroup.NeedsYou, [Message("a", "Contract to sign", "Take action")])));
        await using var context = CreateContext(inbox, orchestrator: orchestrator);
        var tab = Render(context);

        Assert.Contains(CopilotDisclosure.MailData, tab.Find(".copilot-disclosure").TextContent);
        await tab.InvokeAsync(() => GroupButton(tab, PaneInboxGroup.NeedsYou, "Summarize with Copilot").Click());

        var (owner, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal(OwnerId, owner);
        Assert.Equal((JobKind.SummarizeMessages, "gmail-1", "a"), (request.Kind, request.ConnectionAlias, request.MessageId));
        Assert.Empty(inbox.Handled);

        var completed = Job(request.Id, JobKind.SummarizeMessages, "gmail-1", WorkItemStatus.Completed) with
        {
            Summaries = [new TabSummary("summary", "Summary", "Asks for a signature by Friday.", "Sign the contract.")]
        };
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(completed)));
        var result = tab.Find(".message-summary").TextContent;
        Assert.Contains("Asks for a signature by Friday.", result);
        Assert.Contains("Sign the contract.", result);

        var reconnect = completed with { Status = WorkItemStatus.Reconnect, Message = "Reconnect GitHub.", Summaries = [] };
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(reconnect)));
        Assert.Contains("Open Accounts to reconnect.", tab.Find(".message-summary").TextContent);
    }

    [Fact]
    public async Task FiltersAndShowMoreAreSentToTheInboxQuery()
    {
        var page = new PaneInboxPage(PaneInboxGroup.NeedsYou, 30, [Message("a", "Contract to sign", "Take action")]);
        var inbox = new FakeInbox(new PaneInboxOverview([Gmail], [page], 30));
        await using var context = CreateContext(inbox);
        var tab = Render(context);

        await tab.InvokeAsync(() => tab.Find("input[type=search]").Input("lunch"));
        await tab.InvokeAsync(() => tab.Find("input[type=checkbox]").Change(true));
        await tab.InvokeAsync(() => tab.FindAll("select")[1].Change("sender"));
        await tab.InvokeAsync(() => tab.Find("button.show-older").Click());

        var query = inbox.Queries[^1];
        Assert.All(inbox.Queries, q => Assert.Equal(OwnerId, q.OwnerId));
        Assert.Equal("lunch", query.Query.Search);
        Assert.True(query.Query.UnreadOnly);
        Assert.Equal(PaneInboxSort.Sender, query.Query.Sort);
        Assert.Equal(1 + inbox.PageSize, query.Query.Limits[PaneInboxGroup.NeedsYou]);
    }

    [Fact]
    public async Task SelectingAMailboxIsExplicitAndScopesQueuedJobs()
    {
        var selection = new FakeSelection(new("workiq", "Selected workiq."));
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeInbox(PaneInboxOverview.Empty), selection, orchestrator);
        var tab = Render(context);

        Assert.Equal("workiq", tab.FindAll(".list-header .pill")[1].TextContent);
        Assert.True(Button(tab, "Use WorkIQ").HasAttribute("disabled"));

        await tab.InvokeAsync(() => Button(tab, "Use personal").Click());
        await tab.InvokeAsync(() => Button(tab, "Summarize").Click());

        Assert.Equal((OwnerId, "personal", Now), Assert.Single(selection.Selected));
        Assert.Contains("Selected personal.", tab.Markup);
        var (owner, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal(OwnerId, owner);
        Assert.Equal(("mail", JobKind.SummarizeMessages, "personal"), (request.Source, request.Kind, request.ConnectionAlias));
        Assert.Contains("Summarize mail: Queued", tab.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task WithoutASelectionMailboxJobsStayDisabled()
    {
        await using var context = CreateContext(new FakeInbox(PaneInboxOverview.Empty), new FakeSelection(null));

        var tab = Render(context);

        Assert.Contains("Choose a mailbox to continue.", tab.Markup);
        Assert.True(Button(tab, "Sync and classify").HasAttribute("disabled"));
        Assert.True(Button(tab, "Summarize").HasAttribute("disabled"));
        Assert.True(Button(tab, "Prepare cleanup review").HasAttribute("disabled"));
    }

    [Fact]
    public async Task SyncNowQueuesAnOwnerScopedJobAndActiveJobsDisableIt()
    {
        var orchestrator = new FakeOrchestrator();
        var inbox = new FakeInbox(new PaneInboxOverview([Gmail], [], 0));
        await using var context = CreateContext(inbox, orchestrator: orchestrator);
        var tab = Render(context);

        await tab.InvokeAsync(() => Button(tab, "Sync now").Click());

        var (owner, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal(OwnerId, owner);
        Assert.Equal(("mail", JobKind.SyncInbox, "gmail-1", "Sync Alice Gmail"),
            (request.Source, request.Kind, request.ConnectionAlias, request.Title));
        Assert.Contains("Sync Alice Gmail: Queued.", tab.Find("[role=status]").TextContent);

        // A changed sync job reloads the saved Inbox and disables the button while it runs.
        var loads = inbox.Queries.Count;
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(
            Job("sync", JobKind.SyncInbox, "gmail-1", WorkItemStatus.Running))));
        Assert.Equal(loads + 1, inbox.Queries.Count);
        Assert.True(Button(tab, "Syncing…").HasAttribute("disabled"));
    }

    [Fact]
    public async Task ACompletedCleanupPreviewCanBeConfirmedAsADryRun()
    {
        var orchestrator = new FakeOrchestrator();
        var previewId = Guid.NewGuid();
        await using var context = CreateContext(new FakeInbox(PaneInboxOverview.Empty), orchestrator: orchestrator);
        var preview = Job(previewId.ToString(), JobKind.BuildCleanupPreview, "workiq", WorkItemStatus.Completed) with
        {
            Summaries = [new TabSummary("plan", "Plan", "Archive 3 newsletters.")]
        };

        var tab = Render(context, PaneContext(preview));
        Assert.Contains("Archive 3 newsletters.", tab.Markup);
        await tab.InvokeAsync(() => Button(tab, "Confirm review (dry run)").Click());

        var (_, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal((JobKind.ApplyCleanupPlan, "workiq", previewId), (request.Kind, request.ConnectionAlias, request.PreviewJobId));
    }

    [Fact]
    public async Task TransientInboxFailureIsReportedAsUnavailable()
    {
        await using var context = CreateContext(new FakeInbox(PaneInboxOverview.Empty, new TimeoutException()));

        var tab = Render(context);

        Assert.Contains("Saved Inbox data is temporarily unavailable.", tab.Markup);
        Assert.Contains("could not be refreshed", tab.Markup);
    }

    [Fact]
    public async Task WithoutAnOwnerNothingIsLoaded()
    {
        var inbox = new FakeInbox(PaneInboxOverview.Empty);
        var selection = new FakeSelection(new("workiq", "Selected workiq."));
        await using var context = CreateContext(inbox, selection, owner: false);

        var tab = Render(context);

        Assert.Contains("Sign in with an owner identity", tab.Markup);
        Assert.Empty(inbox.Queries);
        Assert.Equal(0, selection.Loads);
        Assert.True(Button(tab, "Use personal").HasAttribute("disabled"));
    }

    private static BunitContext CreateContext(FakeInbox inbox, FakeSelection? selection = null,
        FakeOrchestrator? orchestrator = null, bool owner = true)
    {
        var context = new BunitContext();
        context.Services.AddSingleton<IMailPaneInbox>(inbox);
        context.Services.AddSingleton<IMailboxSelection>(selection ?? new FakeSelection(new("workiq", "Selected workiq.")));
        context.Services.AddSingleton<IAgentOrchestratorService>(orchestrator ?? new FakeOrchestrator());
        context.Services.AddSingleton<IPaneFailures, FakeFailures>();
        context.Services.AddSingleton<TimeProvider>(new FixedTime());
        context.Services.AddLogging();
        var auth = context.AddAuthorization().SetAuthorized("alice");
        if (owner)
        {
            auth.SetClaims(new Claim(OwnerIdentity.ClaimType, OwnerId.ToString()));
        }
        return context;
    }

    private static IRenderedComponent<MailTab> Render(BunitContext context, PaneViewContext? paneContext = null) =>
        context.Render<MailTab>(parameters => parameters.Add(p => p.Context, paneContext ?? PaneContext()));

    private static PaneViewContext PaneContext(params WorkItemProgress[] items) => new(items, null, default, default);

    private static string Group(IRenderedComponent<MailTab> tab, PaneInboxGroup group) => tab.Find($"[data-group={group}]").TextContent;

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<MailTab> tab, string text) =>
        tab.FindAll("button").Single(button => button.TextContent.Trim() == text);

    private static AngleSharp.Dom.IElement GroupButton(IRenderedComponent<MailTab> tab, PaneInboxGroup group, string text) =>
        tab.FindAll($"[data-group={group}] button").Single(button => button.TextContent.Trim() == text);

    private static PaneInboxMessage Message(string id, string subject, string status) =>
        new(Gmail.Alias, id, "sender@example.test", subject, Now.AddHours(-1), false, null, null, status);

    private static PaneInboxOverview Overview(params (PaneInboxGroup Group, PaneInboxMessage[] Messages)[] groups) =>
        new([Gmail], groups.Select(g => new PaneInboxPage(g.Group, g.Messages.Length, g.Messages)).ToArray(),
            groups.Where(g => g.Group == PaneInboxGroup.NeedsYou).Sum(g => g.Messages.Length));

    private static WorkItemProgress Job(string id, JobKind kind, string alias, WorkItemStatus status) =>
        new(id, "mail", kind.ToString(), status, 0, status.ToString(), Now, [], [], kind, alias);

    private sealed class FakeInbox(PaneInboxOverview overview, Exception? failure = null) : IMailPaneInbox
    {
        public int PageSize => 25;
        public List<(Guid OwnerId, PaneInboxQuery Query)> Queries { get; } = [];
        public List<(Guid, string, string, bool)> Handled { get; } = [];

        public Task<PaneInboxOverview> GetOverviewAsync(Guid ownerId, PaneInboxQuery query, CancellationToken ct)
        {
            Queries.Add((ownerId, query with { Limits = new Dictionary<PaneInboxGroup, int>(query.Limits) }));
            return failure is null ? Task.FromResult(overview) : Task.FromException<PaneInboxOverview>(failure);
        }

        public Task<bool> SetHandledAsync(Guid ownerId, string alias, string messageId, bool handled, CancellationToken ct)
        {
            Handled.Add((ownerId, alias, messageId, handled));
            return Task.FromResult(true);
        }
    }

    private sealed class FakeSelection(MailboxSelection? initial) : IMailboxSelection
    {
        public int Loads { get; private set; }
        public List<(Guid, string, DateTimeOffset)> Selected { get; } = [];

        public MailboxSelection? Load(Guid ownerId)
        {
            Loads++;
            return initial;
        }

        public MailboxSelection Select(Guid ownerId, string alias, DateTimeOffset selectedAtUtc)
        {
            Selected.Add((ownerId, alias, selectedAtUtc));
            return new(alias, $"Selected {alias}.");
        }
    }

    private sealed class FakeOrchestrator : IAgentOrchestratorService
    {
        public List<(Guid OwnerId, TabWorkRequest Request)> Requests { get; } = [];

        public Task<WorkItemProgress> QueueAsync(Guid ownerId, TabWorkRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add((ownerId, request));
            return Task.FromResult(new WorkItemProgress(request.Id, request.Source, request.Title, WorkItemStatus.Queued, 0,
                "Queued", Now, [], [], request.Kind, request.ConnectionAlias));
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

    private sealed class FakeFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => exception is TimeoutException;
        public bool IsSavedDataUnavailable(Exception exception) => false;
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
