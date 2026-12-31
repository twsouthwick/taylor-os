using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Cards;
using TayOs.Models;
using TayOs.Pages;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TodayCardContributorRegistrationTests
{
    [Fact]
    public void RegistersContributorsAsScopedServicesAndIgnoresDuplicateRegistrations()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });

        // Act
        builder.TayOs.AddTodayCardContributor<TestContributor>()
            .AddTodayCardContributor<TestContributor>()
            .AddCardActionHandler<TestActionHandler>()
            .AddCardActionHandler<TestActionHandler>();
        var descriptors = builder.Services.Where(service => service.ServiceType == typeof(ITodayCardContributor)).ToArray();
        var actionDescriptors = builder.Services.Where(service => service.ServiceType == typeof(ICardActionHandler)).ToArray();
        using var host = builder.Build();
        using var scope = host.Services.CreateScope();
        var contributor = scope.ServiceProvider.GetRequiredService<ITodayCardContributor>();
        var actionHandler = scope.ServiceProvider.GetRequiredService<ICardActionHandler>();

        // Assert
        Assert.Equal(ServiceLifetime.Scoped, Assert.Single(descriptors).Lifetime);
        Assert.Equal(ServiceLifetime.Scoped, Assert.Single(actionDescriptors).Lifetime);
        Assert.IsType<TestContributor>(contributor);
        Assert.IsType<TestActionHandler>(actionHandler);
    }

    [Fact]
    public void RegistersPageBlocksAsScopedServicesAndIgnoresDuplicateRegistrations()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });

        // Act
        builder.TayOs.AddPageBlock<TestBlock>().AddPageBlock<TestBlock>();
        var descriptors = builder.Services.Where(service => service.ServiceType == typeof(IPageBlock)).ToArray();
        using var host = builder.Build();
        using var scope = host.Services.CreateScope();
        var block = scope.ServiceProvider.GetRequiredService<IPageBlock>();

        // Assert
        Assert.Equal(ServiceLifetime.Scoped, Assert.Single(descriptors).Lifetime);
        Assert.IsType<TestBlock>(block);
    }

    private sealed class TestBlock : IPageBlock
    {
        public PageBlockInfo Info => new("test.block", "Test block");
        public IReadOnlyList<ChangeTopic> RefreshTopics => [];
        public string FallbackText => "Test block unavailable.";
        public Task<Card?> GetCardAsync(ITayOsUser user, CancellationToken cancellationToken) => Task.FromResult<Card?>(null);
    }

    private sealed class TestContributor : ITodayCardContributor
    {
        public string Id => "test.registration";
        public TodayCardPlacement Placement => TodayCardPlacement.Side;
        public int Order => 0;
        public IReadOnlyList<ChangeTopic> RefreshTopics => [];
        public string FallbackText => "Test card unavailable.";
        public Task<Card?> GetCardAsync(CancellationToken cancellationToken) => Task.FromResult<Card?>(null);
    }

    private sealed class TestActionHandler : ICardActionHandler
    {
        public string Verb => "test.registration";
        public Task<CardActionResult> RunAsync(ITayOsUser user, CardActionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(CardActionResult.Done("Done."));
    }
}
