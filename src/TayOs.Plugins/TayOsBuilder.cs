using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Services;

namespace TayOs.Plugins;

public interface ITayOsBuilder
{
    IHostApplicationBuilder Builder { get; }
}

public sealed record AccountProviderDefinition(
    AccountProviderKind Kind, Func<Func<string, string?>, AccountProviderConfiguration> ReadConfiguration);

/// <summary>A named client to which the host applies its outbound provider HTTP policy.</summary>
public sealed record ProviderHttpClient(string Name);

public static class TayOsBuilderExtensions
{
    private static readonly object Key = new();

    extension(IHostApplicationBuilder builder)
    {
        public ITayOsBuilder TayOs
        {
            get
            {
                if (!builder.Properties.TryGetValue(Key, out var value))
                {
                    builder.Properties[Key] = value = new TayOsBuilder(builder);
                }
                return (ITayOsBuilder)value!;
            }
        }
    }

    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddAccountProvider<TProvider>(AccountProviderKind kind,
            Func<Func<string, string?>, AccountProviderConfiguration> readConfiguration)
            where TProvider : class, IAccountProvider
        {
            var services = tayOs.Builder.Services;
            if (!tayOs.AccountProviders.Any(provider => provider.Kind.Id == kind.Id))
            {
                services.AddSingleton(new AccountProviderDefinition(kind, readConfiguration));
                services.TryAddKeyedSingleton<IAccountProvider, TProvider>(kind.Id);
            }
            return tayOs;
        }

        public IEnumerable<AccountProviderDefinition> AccountProviders => tayOs.Builder.Services
            .Where(service => !service.IsKeyedService && service.ServiceType == typeof(AccountProviderDefinition))
            .Select(service => service.ImplementationInstance)
            .OfType<AccountProviderDefinition>();

        public ITayOsBuilder AddAccountScopes(string provider, ConnectedAccountCapabilities capability,
            ConnectedAccountScopeUse use, Type? feature, params string[] scopes)
        {
            tayOs.Builder.Services.Configure<ConnectedAccountScopeOptions>(options => options.Add(provider, capability, use, feature, scopes));
            return tayOs;
        }

        public ITayOsBuilder AddProviderHttpClient(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var services = tayOs.Builder.Services;
            if (!tayOs.ProviderHttpClients.Any(client => client.Name == name))
            {
                services.AddSingleton(new ProviderHttpClient(name));
            }
            return tayOs;
        }

        public IEnumerable<ProviderHttpClient> ProviderHttpClients => tayOs.Builder.Services
            .Where(service => !service.IsKeyedService && service.ServiceType == typeof(ProviderHttpClient))
            .Select(service => service.ImplementationInstance)
            .OfType<ProviderHttpClient>();

        public ITayOsBuilder AddUserFeatureContributor<TContributor>() where TContributor : class, IUserFeatureContributor
        {
            tayOs.Builder.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IUserFeatureContributor, TContributor>());
            return tayOs;
        }

        public ITayOsBuilder AddFeedProvider(FeedSourceKind kind, Func<IServiceProvider, IFeedProvider> factory)
        {
            tayOs.Builder.Services.TryAddKeyedScoped<IFeedProvider>(kind.Id, (services, _) => factory(services));
            return tayOs;
        }

        public ITayOsBuilder AddDbModelPlugin<TPlugin>() where TPlugin : class, IDbModelBuilderPlugin, new()
        {
            var services = tayOs.Builder.Services;
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IDbModelBuilderPlugin, TPlugin>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IDatabaseMigration, PluginDatabaseMigration<TPlugin>>());
            return tayOs;
        }
    }

    private sealed record TayOsBuilder(IHostApplicationBuilder Builder) : ITayOsBuilder;
}
