using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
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

/// <summary>Token-free account features for saved data, keyed by provider ID independently of OAuth configuration.</summary>
public sealed class AccountProviderMetadata(IFeatureCollection features)
{
    public IFeatureCollection Features { get; } = new ReadOnlyFeatureCollection(features);
}

/// <summary>A named client to which the host applies its outbound provider HTTP policy.</summary>
public sealed record ProviderHttpClient(string Name);

public static class TayOsBuilderExtensions
{
    private static readonly object Key = new();
    private static readonly object AccountProviderHandlersKey = new();
    private static readonly object ProviderHttpClientHandlersKey = new();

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
        public ITayOsBuilder AddAccountProvider<TProvider, TRow>(AccountProviderKind kind,
            Func<Func<string, string?>, AccountProviderConfiguration> readConfiguration,
            AccountProviderMetadata? metadata = null)
            where TProvider : class, IAccountProvider
            where TRow : ProviderAccountRow, new()
        {
            var services = tayOs.Builder.Services;
            if (!tayOs.AccountProviders.Any(provider => provider.Kind.Id == kind.Id))
            {
                services.AddSingleton(new AccountProviderDefinition(kind, readConfiguration));
                services.TryAddKeyedSingleton<IAccountProvider, TProvider>(kind.Id);
                services.TryAddKeyedScoped<IProviderAccountStore>(kind.Id, (sp, _) =>
                    ActivatorUtilities.CreateInstance<ProviderAccountStore<TRow>>(sp, kind.Id));
                services.AddSingleton(ProviderAccountStateQuery.For<TRow>(kind.Id));
                if (metadata is not null)
                {
                    services.TryAddKeyedSingleton(kind.Id, metadata);
                }
                var definition = tayOs.AccountProviders.Last(provider => provider.Kind.Id == kind.Id);
                foreach (var handler in Handlers<AccountProviderDefinition>(tayOs, AccountProviderHandlersKey).ToArray())
                {
                    handler(definition);
                }
            }
            return tayOs;
        }

        /// <summary>
        /// Runs <paramref name="configure"/> for each account provider, whether it was added before or after this call, so
        /// the host can configure providers without depending on registration order.
        /// </summary>
        public ITayOsBuilder ConfigureAccountProviders(Action<AccountProviderDefinition> configure)
        {
            Handlers<AccountProviderDefinition>(tayOs, AccountProviderHandlersKey).Add(configure);
            foreach (var provider in tayOs.AccountProviders.ToArray())
            {
                configure(provider);
            }
            return tayOs;
        }

        public IEnumerable<AccountProviderDefinition> AccountProviders => tayOs.Builder.Services
            .Where(service => !service.IsKeyedService && service.ServiceType == typeof(AccountProviderDefinition))
            .Select(service => service.ImplementationInstance)
            .OfType<AccountProviderDefinition>();

        public ITayOsBuilder AddAccountScopes(string provider, ConnectedAccountAccess access,
            IReadOnlyList<string> scopes, params Type[] features)
        {
            tayOs.Builder.Services.PostConfigure<ConnectedAccountScopeOptions>(options => options.Add(provider, access, scopes, features));
            return tayOs;
        }

        public ITayOsBuilder AddAccountAccessArea(ConnectedAccountAccess access, string label)
        {
            tayOs.Builder.Services.Configure<ConnectedAccountScopeOptions>(options => options.RegisterAccessArea(access, label));
            return tayOs;
        }

        public ITayOsBuilder AddAccountScopeNormalizer(string provider, Func<string, string> normalize)
        {
            tayOs.Builder.Services.Configure<ConnectedAccountScopeOptions>(options => options.SetNormalizer(provider, normalize));
            return tayOs;
        }

        public ITayOsBuilder AddProviderHttpClient(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var services = tayOs.Builder.Services;
            if (!tayOs.ProviderHttpClients.Any(client => client.Name == name))
            {
                var client = new ProviderHttpClient(name);
                services.AddSingleton(client);
                foreach (var handler in Handlers<ProviderHttpClient>(tayOs, ProviderHttpClientHandlersKey).ToArray())
                {
                    handler(client);
                }
            }
            return tayOs;
        }

        /// <summary>Runs <paramref name="configure"/> for each provider HTTP client, whether it was added before or after this call.</summary>
        public ITayOsBuilder ConfigureProviderHttpClients(Action<ProviderHttpClient> configure)
        {
            Handlers<ProviderHttpClient>(tayOs, ProviderHttpClientHandlersKey).Add(configure);
            foreach (var client in tayOs.ProviderHttpClients.ToArray())
            {
                configure(client);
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

    private static List<Action<T>> Handlers<T>(ITayOsBuilder tayOs, object key)
    {
        var properties = tayOs.Builder.Properties;
        if (!properties.TryGetValue(key, out var value))
        {
            properties[key] = value = new List<Action<T>>();
        }
        return (List<Action<T>>)value!;
    }

    private sealed record TayOsBuilder(IHostApplicationBuilder Builder) : ITayOsBuilder;
}
