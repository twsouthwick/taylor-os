using Bunit;
using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Media;
using TayOs.Media;
using Xunit;
using static TayOs.Panes.Tests.Media.MediaFakes;

namespace TayOs.Panes.Tests.Media;

[Trait("Category", "Unit")]
public sealed class MediaTodayCardTests
{
    private readonly Guid _owner = Guid.NewGuid();

    [Fact]
    public void TodayShowsAFewContinueWatchingTitlesWithProgressAndNeverReadsLibraries()
    {
        // Arrange
        var inputs = new MediaInputs(
            Account("den", "Den", [Item("a1", "First", 0.25), Item("a2", "Second"), Item("a3", "Third")],
                Library("movies", "Movies", Item("m1", "New movie"))),
            Account("cabin", "Cabin", [Item("c1", "Fourth"), Item("c2", "Fifth")]));
        using var ui = CreateContext(_owner, inputs, out _);

        // Act
        var card = Render(ui);

        // Assert
        card.WaitForAssertion(() =>
            Assert.Equal(["First", "Second", "Third", "Fourth"], card.FindAll(".media-tile__title").Select(title => title.TextContent)));
        Assert.Equal("25", card.Find("[role=progressbar]").GetAttribute("aria-valuenow"));
        Assert.Equal((1, 0), (inputs.ContinueWatchingReads, inputs.OverviewReads));
        Assert.DoesNotContain("New movie", card.Markup);
    }

    [Fact]
    public void WithoutAMediaSourceTheCardRendersNothing()
    {
        // Arrange
        using var ui = CreateContext(_owner, new MediaInputs(), out _);

        // Act
        var card = Render(ui);

        // Assert
        card.WaitForAssertion(() => Assert.Empty(card.Markup.Trim()));
    }

    [Fact]
    public void AnUnavailableServerIsNotedAndAnEmptyListSaysSo()
    {
        // Arrange
        var inputs = new MediaInputs(
            Account("den", "Den", []) with { Status = MediaSourceStatus.Unavailable },
            Account("cabin", "Cabin", []) with { Status = MediaSourceStatus.Reconnect });
        using var ui = CreateContext(_owner, inputs, out _);

        // Act
        var card = Render(ui);

        // Assert
        card.WaitForAssertion(() =>
        {
            Assert.Contains("Den: Media is unavailable.", card.Find("[data-state=media-today-source-unavailable]").TextContent);
            Assert.Equal("./connections/accounts", card.Find("[data-state=media-today-reconnect] a").GetAttribute("href"));
            Assert.Empty(card.FindAll("[data-state=media-today-nothing]"));
        });
    }

    private IRenderedComponent<MediaTodayCard> Render(BunitContext ui) =>
        ui.Render<CascadingValue<PaneNavigation>>(parameters => parameters
            .Add(value => value.Value, new PaneNavigation(new(MediaPaneView.PaneId), default))
            .AddChildContent<MediaTodayCard>(card => card.Add(c => c.Context,
                new PaneViewContext([], null, default, default, OwnerId: _owner))))
            .FindComponent<MediaTodayCard>();
}
