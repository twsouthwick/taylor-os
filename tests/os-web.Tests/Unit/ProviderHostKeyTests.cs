using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class ProviderHostKeyTests
{
    private static readonly IntegrationProvider Keyed = new("keyed", "Keyed cameras");

    [Fact]
    public async Task AConfiguredKeyIsSharedByEveryOwner()
    {
        await using var services = Build(" secret-key ");

        var key = services.GetRequiredKeyedService<ProviderHostKey>(Keyed.Id);

        Assert.True(key.TryGet(out var value));
        Assert.Equal("secret-key", value);
        Assert.DoesNotContain("secret", key.ToString());
        Assert.Equal(new IntegrationProviderHostSetting(Keyed.Id, true), Assert.Single(services.GetServices<IntegrationProviderHostSetting>()));
        Assert.True(await Providers([.. services.GetServices<IntegrationProviderHostSetting>()]).IsEnabledAsync(Keyed.Id, default));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task WithoutAKeyTheProviderIsNotConfiguredAndStaysOff(string? configured)
    {
        await using var services = Build(configured);

        var key = services.GetRequiredKeyedService<ProviderHostKey>(Keyed.Id);

        Assert.False(key.TryGet(out var value));
        Assert.Null(value);
        Assert.Equal(new IntegrationProviderHostSetting(Keyed.Id, false), Assert.Single(services.GetServices<IntegrationProviderHostSetting>()));
        Assert.Same(Keyed, Assert.Single(services.GetServices<IntegrationProvider>()));
        Assert.False(await Providers([.. services.GetServices<IntegrationProviderHostSetting>()]).IsEnabledAsync(Keyed.Id, default));
    }

    private static ServiceProvider Build(string? key)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        if (key is not null)
            builder.Configuration[ProviderHostKey.ConfigurationKey(Keyed.Id)] = key;
        builder.TayOs.AddKeyedIntegrationProvider(Keyed).AddKeyedIntegrationProvider(Keyed);
        return builder.Services.BuildServiceProvider();
    }

    // Neither path reads the owner's saved choices: the provider needs no setup, or the server can't run it.
    private static UserProviders Providers(IReadOnlyList<IntegrationProviderHostSetting> settings) =>
        new(Substitute.For<ITayOsUser>(), new Dictionary<string, IntegrationProvider> { [Keyed.Id] = Keyed },
            Substitute.For<IOwnerChangePublisher>(),
            settings.Where(setting => !setting.Configured).Select(setting => setting.ProviderId).ToHashSet());
}

[Trait("Category", "Unit")]
public sealed class ProviderHostKeyParameterTests
{
    [Fact]
    public void OnlyConfiguredApiKeyParametersAreForwardedToTheirProvider()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Parameters:keyed-cams-api-key"] = "secret",
            ["Parameters:empty-api-key"] = " ",
            ["Parameters:-api-key"] = "secret",
            ["Parameters:bad.id-api-key"] = "secret",
            ["Parameters:copilot-github-token"] = "secret",
        }).Build();

        Assert.Equal([("keyed-cams-api-key", "keyed-cams")], TayOs.AppHost.ProviderHostKeyParameters.Configured(configuration));
        Assert.Equal("Providers__keyed-cams__ApiKey", TayOs.AppHost.ProviderHostKeyParameters.EnvironmentVariable("keyed-cams"));
        Assert.Equal(ProviderHostKey.ConfigurationKey("keyed-cams"),
            TayOs.AppHost.ProviderHostKeyParameters.EnvironmentVariable("keyed-cams").Replace("__", ":"));
    }
}
