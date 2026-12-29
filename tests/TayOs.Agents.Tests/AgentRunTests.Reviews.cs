using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

public sealed partial class AgentRunTests
{
    [PostgresFact]
    public async Task DefinitionReviewsSendOnlyTheDraftsTextAndStayOwnerScoped()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var feed = new AgentFeedTarget(Guid.NewGuid());
        var access = new ToolAccess(alice, feed);
        var agent = new FakeAgent
        {
            Respond = _ => Task.FromResult("""
                {"proposals":[
                  {"field":"instructions","subagent":"","reason":"Bound the result.","replacement":"Summarize the feed in three bullets."},
                  {"field":"tools","subagent":"","reason":"Add mail.","replacement":"tayos.mail"}],
                 "notes":["Add a calendar source."]}
                """)
        };
        await using var services = BuildServices(factory, agent, access);
        await using var aliceScope = await services.OpenUserAsync(alice);
        await using var bobScope = await services.OpenUserAsync(bob);
        var agents = aliceScope.Agents.PrivateAgents;
        var source = (await agents.LoadAsync(default)).Tools.Single(tool => tool.Id == TestAgentTools.Feed).Options.Single().Value;
        var draft = new PrivateAgentDraft(null, null, "Brief", "Summarize the feed.", [new(TestAgentTools.Feed, true, source)]);

        await Assert.ThrowsAsync<PrivateAgentException>(() => agents.ReviewAsync(draft, false, default));
        var review = await agents.ReviewAsync(draft, true, default);
        Assert.Equal(WorkItemStatus.Queued, review.Progress.Status);

        await using var db = new OwnerContexts(factory).CreateDbContext(alice);
        var row = await db.Jobs.AsNoTracking().SingleAsync();
        using (var payload = JsonDocument.Parse(row.Payload))
        {
            Assert.Equal("ReviewId", Assert.Single(payload.RootElement.EnumerateObject()).Name);
        }
        Assert.NotNull(row.ProtectedInput);
        Assert.DoesNotContain(draft.Instructions, row.ProtectedInput);
        Assert.Null(await bobScope.Agents.PrivateAgents.ReadReviewAsync(review.Id, default));
        Assert.Empty((await aliceScope.Agents.History.ListAsync(null, default)).Runs);

        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        Assert.True(await worker.ClaimAndRunAsync(default));

        var read = (await agents.ReadReviewAsync(review.Id, default))!;
        Assert.Equal((WorkItemStatus.Completed, null), (read.Progress.Status, read.Error));
        Assert.Equal((draft.Title, draft.Instructions, draft.Tools.Single()), (read.Reviewed.Title, read.Reviewed.Instructions,
            read.Reviewed.Tools.Single()));
        Assert.Equal([new PrivateAgentProposal(PrivateAgentReviewField.Instructions, null, "Bound the result.",
            "Summarize the feed.", "Summarize the feed in three bullets.")], read.Proposals);
        Assert.Equal(["Add a calendar source."], read.Notes);
        var request = Assert.Single(agent.Requests);
        Assert.Equal(alice, request.Owner);
        Assert.Empty(request.Request.Tools);
        Assert.Contains(AgentDefinitionReviewer.Prompt, request.Request.Instructions);
        var prompt = Assert.Single(agent.Prompts);
        Assert.Contains("Summarize the feed.", prompt);
        Assert.Contains("Synthetic source", prompt);
        Assert.DoesNotContain(source, prompt);
        Assert.DoesNotContain("Synthetic excerpt", prompt);
        Assert.Empty(access.Resolutions);

        agent.Respond = _ => Task.FromResult("Here is a better version of your instructions.");
        var invalid = await agents.ReviewAsync(draft, true, default);
        Assert.True(await worker.ClaimAndRunAsync(default));
        var failed = (await agents.ReadReviewAsync(invalid.Id, default))!;
        Assert.Equal(WorkItemStatus.Failed, failed.Progress.Status);
        Assert.Contains("didn't pass validation", failed.Error);
        Assert.Empty(failed.Proposals);

        await using var disabled = BuildServices(factory, agent, access, allowHostedInference: false);
        await using var disabledScope = await disabled.OpenUserAsync(alice);
        await Assert.ThrowsAsync<PrivateAgentException>(() => disabledScope.Agents.PrivateAgents.ReviewAsync(draft, true, default));
    }
}
