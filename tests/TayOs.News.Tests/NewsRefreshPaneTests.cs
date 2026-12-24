using System.Net;
using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Workstreams;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.NewsRefreshTests;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsRefreshPaneTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task NewsKeepsSavedDigestDuringRefreshAndFailureAndQueueCanCancel()
    {
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var owner = await CreateOwnerAsync(factory, "reader");
        var subscriptionId = await SeedAsync(factory, owner, "publisher");
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var fetcher = NewsFeedTests.FakeFetcher(async (_, ct) =>
        {
            switch (Interlocked.Increment(ref calls))
            {
                case 1: return RssResponse("Saved headline", "Saved excerpt");
                case 2:
                    blocked.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return RssResponse("Must not be saved", "Cancelled");
                default: return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        });
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        await using var ownerScope = await services.GetRequiredService<IServiceScopeFactory>()
            .CreateUserScopeAsync(new TestCurrentUser(owner).User);
        var orchestrator = ownerScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var initial = await orchestrator.QueueAsync(Request("initial"));
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            await WaitAsync(orchestrator, initial.Id, item => item.Status == WorkItemStatus.Completed);
            var subscriptions = new NewsSubscriptions(new NewsSubscriptionStore(new OwnerContexts(factory).For(owner)),
                ownerScope.ServiceProvider.GetRequiredService<FeedSourceBinder>(),
                new NewsOpmlListStore(new OwnerContexts(factory).For(owner), TimeProvider.System), TestUsers.User(owner));
            var savedAt = Assert.Single(await subscriptions.ListAsync()).LastSuccessfulRefreshAtUtc;
            Assert.NotNull(savedAt);
            await using var context = new BunitContext();
            context.Services.AddNewsPane();
            context.Services.AddSingleton<INewsDigestRuns, UnexpectedNewsDigestStart>();
            context.Services.AddSingleton(factory);
            context.Services.AddScoped<IUserDbContextFactory, UserDbContextFactory>();
            context.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            context.Services.AddSingleton(orchestrator);
            context.Services.AddSingleton<INewsSubscriptionStore>(subscriptions);
            context.AddAuthorization().SetAuthorized("reader").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
            context.BindCurrentUser(owner);

            var pane = new PaneViewContext(await orchestrator.GetAllAsync(), null, default, default);
            var news = context.Render<NewsTab>(parameters => parameters.Add(p => p.Title, "News").Add(p => p.Context, pane));
            news.WaitForAssertion(() => Assert.Contains("Saved headline", news.Markup));
            // Find and dispatch each click together on the renderer so a re-render can't retire its handler in between.
            await news.InvokeAsync(() => news.FindAll(".pane-rail-item")
                .Single(item => item.TextContent.Contains("Subscriptions")).ClickAsync(new()));
            await news.InvokeAsync(() => news.FindAll("button")
                .Single(button => button.TextContent.Trim() == "Refresh feeds").ClickAsync(new()));
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var activeJobs = await orchestrator.GetAllAsync();
            var active = Assert.Single(activeJobs, item => item.Status == WorkItemStatus.Running);
            Assert.True(active.CanCancel, $"Expected active refresh {active.Id} to be cancellable: {active.Message}");
            var activePane = pane with
            {
                WorkItems = activeJobs,
                Cancel = Microsoft.AspNetCore.Components.EventCallback.Factory.Create<WorkItemProgress>(
                    this, async item => { await orchestrator.CancelAsync(item.Id); })
            };
            news.Render(parameters => parameters.Add(p => p.Context, activePane));
            await news.InvokeAsync(() => news.FindAll(".pane-rail-item")
                .Single(item => item.TextContent.Contains("All stories")).ClickAsync(new()));
            Assert.Contains("Saved headline", news.Markup);
            Assert.Contains("Feed refresh running", news.Markup);

            // A wide pane keeps the job list beside its detail.
            context.JSInterop.SetupModule("./_content/TayOs.Panes/pane-layout.js").Setup<bool>("openDetail", _ => true).SetResult(false);
            var tasks = context.Render<TasksTab>(parameters => parameters.Add(p => p.Title, "Queue").Add(p => p.Context, activePane));
            await tasks.InvokeAsync(() => tasks.FindAll(".job-row")
                .Single(row => row.QuerySelector(".status-chip")!.TextContent == "Running")
                .ClickAsync(new()));
            tasks.WaitForElement("button[aria-label^='Cancel job:']");
            await tasks.InvokeAsync(() => tasks.Find("button[aria-label^='Cancel job:']").ClickAsync(new()));
            await tasks.InvokeAsync(() => tasks.FindAll(".action-confirmation__actions button")
                .Single(button => button.TextContent.Trim() == "Confirm cancellation").ClickAsync(new()));
            await WaitAsync(orchestrator, active.Id, item => item.Status == WorkItemStatus.Cancelled);
            var saved = Assert.Single(await subscriptions.ReadDigestAsync(default));
            Assert.Equal("Saved headline", saved.Title);

            var failed = await orchestrator.QueueAsync(Request("fails"));
            await WaitAsync(orchestrator, failed.Id, item => item.Status == WorkItemStatus.Failed);
            var failedPane = pane with { WorkItems = await orchestrator.GetAllAsync() };
            news.Render(parameters => parameters.Add(p => p.Context, failedPane));
            Assert.Contains("Saved headline", news.Markup);
            await news.InvokeAsync(() => news.FindAll(".pane-rail-item")
                .Single(item => item.TextContent.Contains("Subscriptions")).ClickAsync(new()));
            await news.InvokeAsync(() => news.Find(".feed-row").ClickAsync(new()));
            news.WaitForAssertion(() => Assert.Contains("Last refresh failed: The feed server returned HTTP 404.", news.Markup));
            Assert.DoesNotContain("No new or updated news", news.Markup);
            Assert.Equal(savedAt, Assert.Single(await subscriptions.ListAsync()).LastSuccessfulRefreshAtUtc);
            Assert.True(await subscriptions.RemoveAsync(subscriptionId));
            Assert.Equal(saved.Key, Assert.Single(await subscriptions.ReadDigestAsync(default)).Key);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }
}
