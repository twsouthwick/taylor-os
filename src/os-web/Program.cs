using TayOs.Agents;
using TayOs.Components;
using TayOs.Data;
using TayOs.Provider.CalDav;
using TayOs.Provider.Google;
using TayOs.Provider.Idaho511;
using TayOs.Provider.Ics;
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
using TayOs.Provider.OpenMeteo;
using TayOs.Provider.Test;
using TayOs.Provider.Udot;
using TayOs.Provider.Wsdot;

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
            .AddIcs()
            .AddCalDav()
            .AddRss()
            .AddOpenMeteo()
            .AddNoaa()
            .AddWsdot()
            .AddIdaho511()
            .AddUdot()
            .AddTestProvider();

        builder.TayOs.AddNews().AddCalendar().AddMail().AddWeather().AddTraffic().AddMountains().AddTasks().AddToday().AddAgents();

        var app = builder.Build();
        app.UseDashboard();
        app.MapDashboard();
        return app;
    }
}
