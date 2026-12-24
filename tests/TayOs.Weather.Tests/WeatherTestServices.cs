using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Plugins;

namespace TayOs.Weather.Tests;

/// <summary>Resolves a provider through its public registration, with fake HTTP clients and time.</summary>
internal static class WeatherTestServices
{
    public static T Resolve<T>(Func<ITayOsBuilder, ITayOsBuilder> add, IHttpClientFactory clients, TimeProvider clock)
        where T : notnull => Build(add, clients, clock).GetRequiredService<T>();

    public static ServiceProvider Build(Func<ITayOsBuilder, ITayOsBuilder> add, IHttpClientFactory clients, TimeProvider clock)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        add(builder.TayOs.AddWeather());
        builder.Services.AddLogging().AddSingleton(clients).AddSingleton(clock);
        return builder.Services.BuildServiceProvider();
    }
}
