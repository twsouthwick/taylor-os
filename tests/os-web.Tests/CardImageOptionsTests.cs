using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TayOs.Cards;
using TayOs.Components.Cards;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CardImageOptionsTests
{
    [Fact]
    public void BindsTheImagePolicyFromConfigurationAndBlocksEverythingByDefault()
    {
        var source = new Uri("https://images.example.com/a.png");
        Assert.Null(Policy([]).Resolve(source));
        Assert.Null(Policy(new() { ["Cards:Images:ProxyUrl"] = "https://proxy.example.com/img" }).Resolve(source));

        var policy = Policy(new()
        {
            ["Cards:Images:AllowedHosts:0"] = "images.example.com",
            ["Cards:Images:ProxyUrl"] = "https://proxy.example.com/img",
        });
        Assert.Equal(source, policy.Resolve(source));
        Assert.Null(policy.Resolve(new Uri("https://other.test/b.png")));
    }

    [Theory]
    [InlineData("Cards:Images:AllowedHosts:0", "https://images.example.com/")]
    [InlineData("Cards:Images:AllowedHosts:0", "*")]
    public void RejectsInvalidImageSettings(string key, string value) =>
        Assert.Throws<OptionsValidationException>(() => Policy(new() { [key] = value }));

    private static CardImagePolicy Policy(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddCardImages();
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<CardImagePolicy>();
    }
}
