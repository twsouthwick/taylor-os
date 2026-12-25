using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tasks;
using TayOs.Weather;

namespace TayOs.Provider.Test;

public static class TestProviderExtensions
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddTestProvider()
        {
            var services = builder.Builder.Services;
            if (!builder.Builder.Environment.IsDevelopment() || services.Any(service => !service.IsKeyedService &&
                service.ServiceType == typeof(ILocalAccountSource) && service.ImplementationType == typeof(TestAccounts)))
                return builder;

            builder.AddIntegrationProvider(TestAccounts.Provider)
                .AddDbModelPlugin<TestFeatureModel>()
                .AddLocalAccountAccess(TestAccounts.Kind.Id, ConnectedAccountAccess.TasksRead, typeof(ITaskReadFeature))
                .AddFeatureProvider<IUserFeatureContext, TestSettingsLink>()
                .AddFeatureProvider<IUserFeatureContext, TestWeatherUserLink>(order: 10)
                .AddFeatureProvider<IWeatherPlaceFeatureContext, TestWeatherPlaceLink>(order: 10)
                .AddFeatureProvider<IAccountFeatureContext, TestTasksLink>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ILocalAccountSource, TestAccounts>());
            services.AddSingleton(new ProviderAccountStateQuery(TestAccounts.Query) { RequiredProviderOptIn = TestAccounts.Kind.Id });
            return builder;
        }
    }
}
