using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TayOs.Cards;
using TayOs.Components.Panes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CardImageOptionsTests
{
    [Fact]
    public void BindsTheImagePolicyFromConfigurationAndBlocksEverythingByDefault()
    {
        Assert.Null(Policy([]).Resolve(new Uri("https://images.example.com/a.png")));

        var policy = Policy(new()
        {
            ["Cards:Images:AllowedHosts:0"] = "images.example.com",
            ["Cards:Images:ProxyUrl"] = "https://proxy.example.com/img",
        });
        Assert.Equal("https://images.example.com/a.png", policy.Resolve(new Uri("https://images.example.com/a.png"))?.AbsoluteUri);
        Assert.StartsWith("https://proxy.example.com/img?url=", policy.Resolve(new Uri("https://other.test/b.png"))?.AbsoluteUri);
    }

    [Theory]
    [InlineData("Cards:Images:AllowedHosts:0", "https://images.example.com/")]
    [InlineData("Cards:Images:ProxyUrl", "http://proxy.example.com/")]
    [InlineData("Cards:Images:ProxyUrl", "/img")]
    public void RejectsInvalidImageSettings(string key, string value) =>
        Assert.Throws<OptionsValidationException>(() => Policy(new() { [key] = value }));

    private static CardImagePolicy Policy(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddCardImages();
        return services.BuildServiceProvider().GetRequiredService<CardImagePolicy>();
    }
}
