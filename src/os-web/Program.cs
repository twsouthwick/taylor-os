using TayOs.Agents;
using TayOs.Components;
using TayOs.Data;
using TayOs.Media;
using TayOs.Provider.CalDav;
using TayOs.Provider.GitHub;
using TayOs.Provider.HomeAssistant;
using TayOs.Home;
using TayOs.Provider.Google;
using TayOs.Provider.Ibi511;
using TayOs.Provider.Ics;
using TayOs.Provider.Immich;
using TayOs.Photos;
using TayOs.Provider.Jellyfin;
using TayOs.Models;
using TayOs.Provider.Rss;
using TayOs.Provider.Microsoft;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.News;
using TayOs.Tasks;
using TayOs.Today;
using TayOs.Mountains;
using TayOs.Traffic;
using TayOs.Weather;
using TayOs.Provider.Noaa;
using TayOs.Provider.Nrcs;
using TayOs.Provider.OpenMeteo;
using TayOs.Provider.Test;
using TayOs.Provider.Wsdot;
using TayOs.Provider.DriveBC;
using TayOs.Provider.AvalancheCanada;
using TayOs.Provider.AvalancheOrg;
using TayOs.Provider.TripCheck;

namespace TayOs;

internal static class DashboardHost
{
    private static Task Main(string[] args) => Build(WebApplication.CreateBuilder(args)).RunAsync();

    internal static WebApplication Build(WebApplicationBuilder builder)
    {
        builder.AddServiceDefaults();
        builder.AddDashboard();
        builder.AddConnectedAccounts();

        builder.TayOs.AddPlatform()
            .AddPostgres()
            .AddMicrosoft()
            .AddGoogle()
            .AddGitHub()
            .AddIcs()
            .AddImmich()
            .AddCalDav()
            .AddHomeAssistant()
            .AddJellyfin()
            .AddRss()
            .AddOpenMeteo()
            .AddNoaa()
            .AddNrcs()
            .AddWsdot()
            .AddDriveBC()
            .AddIbi511()
            .AddAvalancheOrg()
            .AddAvalancheCanada()
            .AddTripCheck()
            .AddTestProvider();

        builder.TayOs.AddNews().AddCalendar().AddMail().AddWeather().AddTraffic().AddMountains().AddTasks().AddToday().AddAgents().AddHome().AddPhotos().AddMedia();

        var app = builder.Build();
        app.UseDashboard();
        app.MapDashboard();
        return app;
    }
}
