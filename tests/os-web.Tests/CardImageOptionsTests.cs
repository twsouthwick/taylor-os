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
    public void AnUnconfiguredImagePolicyBlocksEveryImage()
    {
        // Arrange
        var policy = Policy([]);

        // Act
        var resolved = policy.Resolve(new Uri("https://images.example.com/a.png"));

        // Assert
        Assert.Null(resolved);
    }

    [Fact]
    public void AConfiguredImagePolicyProxiesOnlyItsAllowedHosts()
    {
        // Arrange
        var policy = Policy(new()
        {
            ["Cards:Images:AllowedHosts:0"] = "images.example.com",
            ["Cards:Images:ProxyUrl"] = "https://proxy.example.com/img",
        });

        // Act
        var allowed = policy.Resolve(new Uri("https://images.example.com/a.png"));
        var other = policy.Resolve(new Uri("https://other.test/b.png"));

        // Assert
        Assert.StartsWith("https://proxy.example.com/img?url=", allowed?.AbsoluteUri);
        Assert.Null(other);
    }

    [Theory]
    [InlineData("Cards:Images:AllowedHosts:0", "https://images.example.com/")]
    [InlineData("Cards:Images:ProxyUrl", "http://proxy.example.com/")]
    [InlineData("Cards:Images:ProxyUrl", "/img")]
    public void InvalidImageSettingsAreRejected(string key, string value)
    {
        // Arrange
        var settings = new Dictionary<string, string?> { [key] = value };

        // Act & Assert
        Assert.Throws<OptionsValidationException>(() => Policy(settings));
    }

    private static CardImagePolicy Policy(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddCardImages();
        return services.BuildServiceProvider().GetRequiredService<CardImagePolicy>();
    }
}
