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
        // Arrange
        const string configured = " secret-key ";

        // Act
        await using var services = Build(configured);

        // Assert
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
        // Arrange

        // Act
        await using var services = Build(configured);

        // Assert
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
        // Arrange
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Parameters:keyed-cams-api-key"] = "secret",
            ["Parameters:empty-api-key"] = " ",
            ["Parameters:-api-key"] = "secret",
            ["Parameters:bad.id-api-key"] = "secret",
            ["Parameters:copilot-github-token"] = "secret",
        }).Build();

        // Act
        var configured = TayOs.AppHost.ProviderHostKeyParameters.Configured(configuration);

        // Assert
        Assert.Equal([("keyed-cams-api-key", "keyed-cams")], configured);
    }

    [Fact]
    public void TheApiKeyEnvironmentVariableMatchesTheProvidersConfigurationKey()
    {
        // Arrange
        const string provider = "keyed-cams";

        // Act
        var variable = TayOs.AppHost.ProviderHostKeyParameters.EnvironmentVariable(provider);

        // Assert
        Assert.Equal("Providers__keyed-cams__ApiKey", variable);
        Assert.Equal(ProviderHostKey.ConfigurationKey(provider), variable.Replace("__", ":"));
    }
}
