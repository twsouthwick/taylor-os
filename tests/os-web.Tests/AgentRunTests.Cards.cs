using Microsoft.Extensions.DependencyInjection;
using TayOs.Cards;
using TayOs.Components.Panes.AgentRuns;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.AgentRuns;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

public sealed partial class AgentRunTests
{
    [PostgresFact]
    public async Task OptedInAgentsRequestAndSaveACardAndFallBackToTheirText()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var owner = await new AppUserStore(factory, TimeProvider.System)
            .ResolveAsync("https://login.example.test", "owner", null, default);
        var agent = new FakeAgent();
        await using var services = BuildServices(factory, agent, new(owner));
        await using var scope = services.CreateUserScope(owner);
        var agents = scope.ServiceProvider.GetRequiredService<IPrivateAgentsPaneSource>();
        var history = scope.ServiceProvider.GetRequiredService<IAgentRunsPaneSource>();
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);

        await agents.SaveAsync(new(null, null, "Card agent", "Summarize.", []) { CardOutput = true }, default);
        var saved = Assert.Single((await agents.LoadAsync(default)).Agents).Draft;
        Assert.True(saved.CardOutput);
        agent.Respond = _ => Task.FromResult("""
            {"type":"AdaptiveCard","version":"1.5","fallbackText":"Unread: 3","body":[
              {"type":"TextBlock","text":"Summary","style":"heading","isSubtle":false},
              {"type":"FactSet","facts":[{"title":"Unread","value":"3"}]}]}
            """);
        var carded = await agents.StartAsync(saved.Id!.Value, 1, true, default);
        Assert.True(await worker.ClaimAndRunAsync(default));
        var request = Assert.Single(agent.Requests).Request;
        Assert.Equal("AdaptiveCard", request.ResponseSchema!.Value.GetProperty("properties").GetProperty("type")
            .GetProperty("enum")[0].GetString());
        Assert.Contains("Adaptive Card", Assert.Single(agent.Prompts));
        var result = (await history.ReadAsync(carded, default))!.Result!;
        Assert.Equal(("Unread: 3", false), (result.Text, result.CardUnavailable));
        Assert.Equal(new Fact("Unread", "3"), Assert.Single(Assert.IsType<FactSet>(result.Card!.Body[1]).Facts));

        agent.Respond = _ => Task.FromResult("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Safe text.","body":[{"type":"TextBlock","text":"<b>x</b>"}]}""");
        var fallback = await agents.StartAsync(saved.Id!.Value, 1, true, default);
        Assert.True(await worker.ClaimAndRunAsync(default));
        result = (await history.ReadAsync(fallback, default))!.Result!;
        Assert.Equal(("Safe text.", null, true), (result.Text, result.Card, result.CardUnavailable));

        await agents.SaveAsync(saved with { CardOutput = false }, default);
        agent.Respond = _ => Task.FromResult("Plain result.");
        var plain = await agents.StartAsync(saved.Id!.Value, 2, true, default);
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.Null(agent.Requests[^1].Request.ResponseSchema);
        result = (await history.ReadAsync(plain, default))!.Result!;
        Assert.Equal(("Plain result.", null, false), (result.Text, result.Card, result.CardUnavailable));
    }
}
