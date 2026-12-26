using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Mail;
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
                .AddLocalAccountAccess(TestAccounts.Kind.Id, ConnectedAccountAccess.MailRead,
                    typeof(IInboxChangesFeature), typeof(IMessageBodyFeature))
                .AddLocalAccountAccess(TestAccounts.Kind.Id, ConnectedAccountAccess.CalendarRead, typeof(ICalendarReadFeature))
                .AddFeatureProvider<IUserFeatureContext, TestSettingsLink>()
                .AddFeatureProvider<IUserFeatureContext, TestNewsSources>(order: 1)
                .AddFeatureProvider<IFeedFeatureContext, TestNewsLink>()
                .AddFeatureProvider<IUserFeatureContext, TestWeatherUserLink>(order: 10)
                .AddFeatureProvider<IWeatherPlaceFeatureContext, TestWeatherPlaceLink>(order: 10)
                .AddFeatureProvider<IAccountFeatureContext, TestTasksLink>()
                .AddFeatureProvider<IAccountFeatureContext, TestMailLink>()
                .AddFeatureProvider<IAccountFeatureContext, TestCalendarLink>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ILocalAccountSource, TestAccounts>());
            services.AddSingleton(new ProviderAccountStateQuery(TestAccounts.Query) { RequiredProviderOptIn = TestAccounts.Kind.Id });
            return builder;
        }
    }
}
