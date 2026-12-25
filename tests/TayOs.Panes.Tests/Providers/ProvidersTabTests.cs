using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Providers;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Providers;

[Trait("Category", "Unit")]
public sealed class ProvidersTabTests
{
    [Fact]
    public async Task ChangesOnlyTheSelectedProviderOnTheCascadedUser()
    {
        await using var ui = new BunitContext();
        ui.Services.AddLogging().AddSingleton(Substitute.For<IPaneFailures>());
        var owner = Guid.NewGuid();
        var choices = Substitute.For<IUserProviders>();
        ui.Services.AddCascadingValue<ITayOsUser>(services =>
        {
            var user = new TestCurrentUser(owner, services);
            user.Features.Set(choices);
            return user;
        });
        var copilot = new IntegrationProvider("copilot", "GitHub Copilot");
        var embeddings = new IntegrationProvider("embeddings", "Embeddings");
        var enabled = false;
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult<IReadOnlyList<IntegrationProviderChoice>>([new(copilot, enabled), new(embeddings, false)]));
        choices.SetEnabledAsync(copilot.Id, true, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            enabled = true;
            return Task.CompletedTask;
        });

        var tab = ui.Render<ProvidersTab>();
        var enable = tab.FindAll("button").Single(button => button.TextContent.Trim() == "Enable GitHub Copilot");
        enable.Click();

        tab.WaitForAssertion(() =>
        {
            Assert.Contains(tab.FindAll("button"), button => button.TextContent.Trim() == "Disable GitHub Copilot");
            Assert.Contains(tab.FindAll("button"), button => button.TextContent.Trim() == "Enable Embeddings");
        });
        await choices.Received(1).SetEnabledAsync(copilot.Id, true, Arg.Any<CancellationToken>());
        await choices.DidNotReceive().SetEnabledAsync(embeddings.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }
}
