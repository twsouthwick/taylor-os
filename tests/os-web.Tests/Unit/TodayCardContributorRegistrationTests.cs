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
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.TayOs.AddTodayCardContributor<TestContributor>()
            .AddTodayCardContributor<TestContributor>()
            .AddCardActionHandler<TestActionHandler>()
            .AddCardActionHandler<TestActionHandler>();

        var descriptor = Assert.Single(builder.Services, service => service.ServiceType == typeof(ITodayCardContributor));
        Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
        var actionDescriptor = Assert.Single(builder.Services, service => service.ServiceType == typeof(ICardActionHandler));
        Assert.Equal(ServiceLifetime.Scoped, actionDescriptor.Lifetime);

        using var host = builder.Build();
        using var scope = host.Services.CreateScope();
        Assert.IsType<TestContributor>(scope.ServiceProvider.GetRequiredService<ITodayCardContributor>());
        Assert.IsType<TestActionHandler>(scope.ServiceProvider.GetRequiredService<ICardActionHandler>());
    }

    [Fact]
    public void RegistersPageBlocksAsScopedServicesAndIgnoresDuplicateRegistrations()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.TayOs.AddPageBlock<TestBlock>().AddPageBlock<TestBlock>();

        var descriptor = Assert.Single(builder.Services, service => service.ServiceType == typeof(IPageBlock));
        Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);

        using var host = builder.Build();
        using var scope = host.Services.CreateScope();
        Assert.IsType<TestBlock>(scope.ServiceProvider.GetRequiredService<IPageBlock>());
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
