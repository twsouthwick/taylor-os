using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Google;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

internal static class TestAccountProviders
{
    public const string GoogleCalendarClient = "GoogleCalendarProvider";

    public static void RegisterTestAccountProviders(this IHostApplicationBuilder builder) =>
        builder.TayOs.AddAccountProvider<GraphAccountProvider>(GraphAccountProvider.ProviderKind, GraphAccountProvider.ReadConfiguration)
            .AddGoogle();

    public static ConnectedAccountSettings Settings(Func<string, string?>? read = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.RegisterTestAccountProviders();
        return new ConnectedAccountSettings(builder.TayOs.AccountProviders, read ?? (_ => null));
    }

    public static void AddTestGoogle(this IServiceCollection services)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        var existing = builder.Services.Count;
        builder.TayOs.AddGoogle();
        // Copy only the plugin registrations so collection-only fixtures don't import a second host's services.
        foreach (var descriptor in builder.Services.Skip(existing))
        {
            services.Add(descriptor);
        }
    }
}
