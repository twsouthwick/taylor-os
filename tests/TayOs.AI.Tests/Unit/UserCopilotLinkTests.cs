using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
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
    private static ChatMessage[] CreateMessages() => [new(ChatRole.User, "Synthetic prompt.")];

    [Fact]
    public async Task TheLinkGivesTheUserItsOwnSessionsAndChatClient()
    {
        // Arrange
        await using var services = Services(new FakeAgentFactory(new FakeAIAgent("Synthetic reply.")));
        await using var lifetime = new FeatureHostLifetime(error => throw error);
        var user = new User(Guid.NewGuid(), lifetime.CreateFeatures());
        user.Features.Set(Substitute.For<IUserProviders>());
        var next = false;

        // Act
        await new UserCopilotLink().AddFeaturesAsync(new Context(user, services), () =>
        {
            next = true;
            return ValueTask.CompletedTask;
        }, default);

        // Assert
        Assert.True(next);
        Assert.NotNull(user.CopilotSessionStore);
        Assert.Same(user.CopilotSessionStore, user.CopilotSessions);
        Assert.IsType<CopilotChatClient>(user.Features.Get<IChatClient>());
    }

    [Fact]
    public async Task AnEnabledChatUsesTheLinkedUserAsItsOwner()
    {
        // Arrange
        var factory = new FakeAgentFactory(new FakeAIAgent("Synthetic reply."));
        await using var services = Services(factory);
        await using var lifetime = new FeatureHostLifetime(error => throw error);
        var choices = Substitute.For<IUserProviders>();
        choices.IsEnabledAsync(CopilotChatClient.Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        var (user, chat) = await LinkAsync(services, lifetime, choices);

        // Act
        var reply = await chat.GetResponseAsync(CreateMessages());

        // Assert
        Assert.Equal("Synthetic reply.", reply.Text);
        Assert.Equal(user.Id, Assert.Single(factory.Requests).OwnerId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisabledChatDoesNotCreateAnAgentEvenAfterAnEarlierEnabledRequest(bool previouslyEnabled)
    {
        // Arrange
        var factory = new FakeAgentFactory(new FakeAIAgent("Synthetic reply."));
        await using var services = Services(factory);
        await using var lifetime = new FeatureHostLifetime(error => throw error);
        var choices = Substitute.For<IUserProviders>();
        var (_, chat) = await LinkAsync(services, lifetime, choices);
        if (previouslyEnabled)
        {
            choices.IsEnabledAsync(CopilotChatClient.Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
            await chat.GetResponseAsync(CreateMessages());
        }
        choices.IsEnabledAsync(CopilotChatClient.Provider.Id, Arg.Any<CancellationToken>()).Returns(false);

        // Act
        var failure = await Record.ExceptionAsync(() => chat.GetResponseAsync(CreateMessages()));

        // Assert
        Assert.IsType<ProviderDisabledException>(failure);
        Assert.Equal(previouslyEnabled ? 1 : 0, factory.Requests.Count);
    }

    [Fact]
    public async Task ClosingTheUserDisposesItsChatClient()
    {
        // Arrange
        var factory = new FakeAgentFactory(new FakeAIAgent("Synthetic reply."));
        await using var services = Services(factory);
        var lifetime = new FeatureHostLifetime(error => throw error);
        var choices = Substitute.For<IUserProviders>();
        choices.IsEnabledAsync(CopilotChatClient.Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        var (_, chat) = await LinkAsync(services, lifetime, choices);

        // Act
        await lifetime.DisposeAsync();

        // Assert
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            chat.GetResponseAsync([new ChatMessage(ChatRole.User, "After the user closed.")]));
        Assert.Empty(factory.Requests);
    }

    private static ServiceProvider Services(IAgentFactory factory) => new ServiceCollection()
        .AddSingleton(factory)
        .AddSingleton(Options.Create(new CopilotOptions()))
        .AddSingleton(TimeProvider.System)
        .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
        .AddSingleton(Substitute.For<IJobStateStore>())
        .BuildServiceProvider();

    private static async Task<(User User, IChatClient Chat)> LinkAsync(IServiceProvider services, FeatureHostLifetime lifetime,
        IUserProviders choices)
    {
        var user = new User(Guid.NewGuid(), lifetime.CreateFeatures());
        user.Features.Set(choices);
        await new UserCopilotLink().AddFeaturesAsync(new Context(user, services), () => ValueTask.CompletedTask, default);
        return (user, user.Features.GetRequiredFeature<IChatClient>());
    }

    private sealed record User(Guid Id, IFeatureCollection Features) : ITayOsUser
    {
        public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);
    }

    private sealed record Context(ITayOsUser Host, IServiceProvider Services) : IUserFeatureContext
    {
        public void Watch(ChangeTopic topic) { }
    }
}
