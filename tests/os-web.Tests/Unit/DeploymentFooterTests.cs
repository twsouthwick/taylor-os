using Bunit;
using TayOs.Components.Layout;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class DeploymentFooterTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456")]
    [InlineData("0123456789abcdef0123456789abcdef0123456z")]
    public void OmitsFooterWithoutAUsableRevision(string? revision)
    {
        using var ui = new BunitContext();
        var footer = ui.Render<DeploymentFooter>(parameters => parameters.Add(component => component.Revision, revision));

        Assert.Empty(footer.Markup);
    }
}
