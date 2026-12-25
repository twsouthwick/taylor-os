using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using TayOs.Ai;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class UserCopilotLinkTests
{
    [Fact]
    public async Task TheLinkGivesTheUserItsOwnSessionsAndChatClientWhichCloseWithTheUser()
    {
        var factory = new FakeAgentFactory(new FakeAIAgent("Synthetic reply."));
        await using var services = new ServiceCollection()
            .AddSingleton<IAgentFactory>(factory)
            .AddSingleton(Options.Create(new CopilotOptions()))
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .AddSingleton(Substitute.For<IJobStateStore>())
            .BuildServiceProvider();
        var lifetime = new FeatureHostLifetime(error => throw error);
        var user = new User(Guid.NewGuid(), lifetime.CreateFeatures());
        var choices = Substitute.For<IUserProviders>();
        user.Features.Set(choices);
        var next = false;

        await new UserCopilotLink().AddFeaturesAsync(new Context(user, services), () =>
        {
            next = true;
            return ValueTask.CompletedTask;
        }, default);

        Assert.True(next);
        Assert.Same(user.CopilotSessionStore, user.CopilotSessions);
        var chat = Assert.IsType<CopilotChatClient>(user.Features.Get<IChatClient>());
        var messages = new[] { new ChatMessage(ChatRole.User, "Synthetic prompt.") };
        await Assert.ThrowsAsync<ProviderDisabledException>(() => chat.GetResponseAsync(messages));
        Assert.Empty(factory.Requests);
        choices.IsEnabledAsync(CopilotChatClient.Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        var reply = await chat.GetResponseAsync(messages);
        Assert.Equal("Synthetic reply.", reply.Text);
        Assert.Equal(user.Id, Assert.Single(factory.Requests).OwnerId);
        choices.IsEnabledAsync(CopilotChatClient.Provider.Id, Arg.Any<CancellationToken>()).Returns(false);
        await Assert.ThrowsAsync<ProviderDisabledException>(() => chat.GetResponseAsync(messages));

        await lifetime.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            chat.GetResponseAsync([new ChatMessage(ChatRole.User, "After the user closed.")]));
        Assert.Single(factory.Requests);
    }

    private sealed record User(Guid Id, Microsoft.AspNetCore.Http.Features.IFeatureCollection Features) : ITayOsUser
    {
        public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);
    }

    private sealed record Context(ITayOsUser Host, IServiceProvider Services) : IUserFeatureContext
    {
        public void Watch(ChangeTopic topic) { }
    }
}
