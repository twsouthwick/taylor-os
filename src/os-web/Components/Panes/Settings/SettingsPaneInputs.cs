using System.Reflection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Components.Panes.Settings;

internal static class SettingsPaneInputs
{
    public static IServiceCollection AddSettingsPaneInputs(this IServiceCollection services)
    {
        services.TryAddSingleton(new DeploymentRevision(typeof(SettingsPaneInputs).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "GitRevision")?.Value));
        return services.AddPaneView<SettingsPaneView>();
    }
}
