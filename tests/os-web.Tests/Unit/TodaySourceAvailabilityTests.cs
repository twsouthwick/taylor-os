using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Today;
using TayOs.Mountains;
using TayOs.News;
using TayOs.Services;
using TayOs.Tasks;
using TayOs.Tests.Infrastructure;
using TayOs.Weather;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TodaySourceAvailabilityTests
{
    [Theory]
    [InlineData("none", false)]
    [InlineData("opt-in", false)]
    [InlineData("unavailable", false)]
    [InlineData("disabled", false)]
    [InlineData("unrelated-account", false)]
    [InlineData("calendar", true)]
    [InlineData("mail", true)]
    [InlineData("tasks", true)]
    [InlineData("feed", true)]
    [InlineData("weather", true)]
    [InlineData("ski", true)]
    public async Task RegisteredModulesDecideWhichSourcesMakeTodayAndNewspaperAvailable(string kind, bool expected)
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.TayOs.AddMail().AddCalendar().AddTasks().AddNews().AddWeather().AddMountains();
        builder.Services.AddPaneView<TodayPaneView>().AddPaneView<NewspaperPaneView>();
        await using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();
        var user = TestUsers.Features(Guid.NewGuid());
        var places = Substitute.For<IUserWeatherPlaces>();
        places.ListAsync(Arg.Any<CancellationToken>()).Returns(kind == "weather" ? [Substitute.For<IWeatherPlace>()] : []);
        user.Features.Set(places);
        var resorts = Substitute.For<ISkiResorts>();
        resorts.ListAsync(Arg.Any<CancellationToken>()).Returns(kind == "ski"
            ? [new SavedSkiResort(1, "Fixture Mountain", 46, -121, null, null)] : []);
        user.Features.Set(resorts);

        if (kind == "opt-in")
        {
            var choices = Substitute.For<IUserProviders>();
            choices.ListAsync(Arg.Any<CancellationToken>()).Returns([new(new("fixture", "Fixture provider"), true)]);
            choices.IsEnabledAsync("fixture", Arg.Any<CancellationToken>()).Returns(true);
            user.Features.Set(choices);
        }
        else if (kind is "unavailable" or "disabled")
        {
            user.Features.AddKeyed("fixture", new AccountProviderUnavailable("fixture", "fixture", "Fixture account",
                MailAccountAccess.Read) { DisabledProviderName = kind == "disabled" ? "Fixture provider" : null });
        }
        else if (kind == "feed")
        {
            var source = Substitute.For<IFeedSource>();
            source.Id.Returns(Guid.NewGuid());
            user.Features.AddFeed(source);
        }
        else if (kind is "calendar" or "mail" or "tasks" or "unrelated-account")
        {
            var account = Substitute.For<IConnectedAccount>();
            account.Features.Returns(new FeatureCollection());
            if (kind == "calendar") account.Features.Set(Substitute.For<ICalendarReadFeature>());
            if (kind == "mail") account.Features.Set(Substitute.For<IInboxChangesFeature>());
            if (kind == "tasks") account.Features.Set(Substitute.For<ITaskReadFeature>());
            if (kind == "unrelated-account") account.Features.Set(Substitute.For<IMessageBodyFeature>());
            user.Features.AddKeyed("fixture", account);
        }

        var views = scope.ServiceProvider.GetRequiredService<PaneViewManager>();

        // Act
        var visibility = await views.ReadVisibilityAsync(user, Substitute.For<IPaneFailures>(), NullLogger.Instance, null, default);

        // Assert
        Assert.Equal(expected, visibility.DefaultPaneConfirmed);
        Assert.Equal(expected, !visibility.HiddenPanes.Contains(TodayPaneView.PaneId));
        Assert.Equal(expected && kind != "ski", !visibility.HiddenPanes.Contains(NewspaperPaneView.PaneId));
    }
}
