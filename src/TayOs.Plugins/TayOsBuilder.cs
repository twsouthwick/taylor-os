using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Plugins;

public interface ITayOsBuilder
{
    IHostApplicationBuilder Builder { get; }
}

public sealed record AccountProviderDefinition(
    AccountProviderKind Kind, Func<Func<string, string?>, AccountProviderConfiguration> ReadConfiguration)
{
    public IReadOnlyList<AccountCredentialField>? CredentialFields { get; init; }
    public bool RequireExplicitAccessSelection { get; init; }
    public string Description { get; init; } = "";
    public IReadOnlyList<Type> Capabilities { get; init; } = [];
}

/// <summary>Token-free account features for saved data, keyed by provider ID independently of OAuth configuration.</summary>
public sealed class AccountProviderMetadata(IFeatureCollection features)
{
    public IFeatureCollection Features { get; } = new ReadOnlyFeatureCollection(features);
}

/// <summary>A named client to which the host applies its outbound provider HTTP policy.</summary>
public sealed record ProviderHttpClient(string Name);

public static class TayOsBuilderExtensions
{
    private sealed record AccessAreaRegistration(AccountAccessDefinition Definition) : IConfigureOptions<ConnectedAccountScopeOptions>
    {
        public void Configure(ConnectedAccountScopeOptions options) => options.RegisterAccessArea(Definition);
    }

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
        /// <summary>Declares stable identity and display metadata without constructing the integration.</summary>
        public ITayOsBuilder AddIntegrationProvider(IntegrationProvider provider)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(provider.DisplayName);
            if (provider.Id.Length is 0 or > 64 || !provider.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new ArgumentException("Register a stable integration provider ID of at most 64 characters.", nameof(provider));

            var services = tayOs.Builder.Services;
            var existing = services.Where(service => !service.IsKeyedService && service.ServiceType == typeof(IntegrationProvider))
                .Select(service => service.ImplementationInstance).OfType<IntegrationProvider>()
                .FirstOrDefault(candidate => candidate.Id == provider.Id);
            if (existing is null)
                services.AddSingleton(provider);
            else if (existing != provider)
                throw new InvalidOperationException($"Integration provider '{provider.Id}' was already registered with different metadata.");
            return tayOs;
        }

        public ITayOsBuilder AddAccountProvider<TProvider, TRow>(AccountProviderKind kind,
            Func<Func<string, string?>, AccountProviderConfiguration> readConfiguration,
            AccountProviderMetadata? metadata = null)
            where TProvider : class, IAccountProvider
            where TRow : ProviderAccountRow, new() =>
            tayOs.AddAccountProvider<TProvider, TRow>(kind, readConfiguration, "", [], metadata);

        public ITayOsBuilder AddAccountProvider<TProvider, TRow>(AccountProviderKind kind,
            Func<Func<string, string?>, AccountProviderConfiguration> readConfiguration,
            string description, IReadOnlyList<Type> capabilities, AccountProviderMetadata? metadata = null)
            where TProvider : class, IAccountProvider
            where TRow : ProviderAccountRow, new() =>
            RegisterAccountProvider<TProvider, TRow>(tayOs,
                new(kind, readConfiguration) { Description = description, Capabilities = capabilities }, metadata);

        public ITayOsBuilder AddCredentialAccountProvider<TProvider, TRow>(AccountProviderKind kind,
            IReadOnlyList<AccountCredentialField> fields, AccountProviderMetadata? metadata = null)
            where TProvider : class, ICredentialAccountProvider
            where TRow : CredentialAccountRow, new() =>
            tayOs.AddCredentialAccountProvider<TProvider, TRow>(kind, fields, "", [], metadata);

        public ITayOsBuilder AddCredentialAccountProvider<TProvider, TRow>(AccountProviderKind kind,
            IReadOnlyList<AccountCredentialField> fields, string description, IReadOnlyList<Type> capabilities,
            AccountProviderMetadata? metadata = null)
            where TProvider : class, ICredentialAccountProvider
            where TRow : CredentialAccountRow, new() =>
            tayOs.AddCredentialAccountProvider<TProvider, TRow>(kind, fields, description, capabilities,
                requireExplicitAccessSelection: false, metadata);

        public ITayOsBuilder AddCredentialAccountProvider<TProvider, TRow>(AccountProviderKind kind,
            IReadOnlyList<AccountCredentialField> fields, string description, IReadOnlyList<Type> capabilities,
            bool requireExplicitAccessSelection, AccountProviderMetadata? metadata = null)
            where TProvider : class, ICredentialAccountProvider
            where TRow : CredentialAccountRow, new()
        {
            if (fields.Count == 0 || fields.Any(field => string.IsNullOrWhiteSpace(field.Label) || field.Name.Length == 0
                    || !field.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') || !Enum.IsDefined(field.Kind))
                || fields.Select(field => field.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Count)
            {
                throw new ArgumentException("Register distinct credential fields with a name, label and field kind.", nameof(fields));
            }
            return RegisterAccountProvider<TProvider, TRow>(tayOs,
                new(kind, _ => AccountProviderConfiguration.NotConfigured(kind))
                {
                    CredentialFields = Array.AsReadOnly(fields.ToArray()),
                    RequireExplicitAccessSelection = requireExplicitAccessSelection,
                    Description = description,
                    Capabilities = capabilities
                },
                metadata);
        }

        public ITayOsBuilder AddCredentialAccountAccess(string provider, string access, params Type[] features) =>
            tayOs.AddCredentialAccountAccess(provider, access, includesWriteAccess: false, features);

        public ITayOsBuilder AddCredentialAccountAccess(string provider, string access, bool includesWriteAccess, params Type[] features)
        {
            tayOs.Builder.Services.PostConfigure<ConnectedAccountScopeOptions>(options => options.AddCredentialAccess(provider, access, features, includesWriteAccess));
            return tayOs;
        }

        /// <summary>Offers a grant in Connections without advertising it to feature setup.</summary>
        public ITayOsBuilder AddCredentialGrantArea(string provider, string access, params Type[] features)
        {
            tayOs.Builder.Services.PostConfigure<ConnectedAccountScopeOptions>(options =>
                options.AddCredentialAccess(provider, access, features, includesWriteAccess: false, grantOnly: true));
            return tayOs;
        }

        /// <summary>Registers a capability of a provider-managed account that has no external credentials.</summary>
        public ITayOsBuilder AddLocalAccountAccess(string provider, string access, params Type[] features) =>
            tayOs.AddCredentialAccountAccess(provider, access, features);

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

        public ITayOsBuilder AddAccountScopes(string provider, string access, IReadOnlyList<string> scopes, params Type[] features) =>
            tayOs.AddAccountScopes(provider, access, scopes, includesWriteAccess: false, features);

        public ITayOsBuilder AddAccountScopes(string provider, string access, IReadOnlyList<string> scopes,
            bool includesWriteAccess, params Type[] features)
        {
            tayOs.Builder.Services.PostConfigure<ConnectedAccountScopeOptions>(options => options.Add(provider, access, scopes, features, includesWriteAccess));
            return tayOs;
        }

        public ITayOsBuilder AddAccountAccessArea(AccountAccessDefinition definition)
        {
            var services = tayOs.Builder.Services;
            services.AddOptions();
            if (!services.Any(service => !service.IsKeyedService
                && service.ImplementationInstance is AccessAreaRegistration registration && registration.Definition == definition))
            {
                services.AddSingleton<IConfigureOptions<ConnectedAccountScopeOptions>>(new AccessAreaRegistration(definition));
            }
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

        public ITayOsBuilder AddDbModelPlugin<TPlugin>() where TPlugin : class, IDbModelBuilderPlugin, new()
        {
            var services = tayOs.Builder.Services;
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IDbModelBuilderPlugin, TPlugin>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IDatabaseMigration, PluginDatabaseMigration<TPlugin>>());
            return tayOs;
        }
    }

    private static ITayOsBuilder RegisterAccountProvider<TProvider, TRow>(ITayOsBuilder tayOs,
        AccountProviderDefinition definition, AccountProviderMetadata? metadata)
        where TProvider : class, IAccountProvider
        where TRow : ProviderAccountRow, new()
    {
        var id = definition.Kind.Id;
        if (tayOs.AccountProviders.Any(provider => provider.Kind.Id == id))
        {
            return tayOs;
        }
        var services = tayOs.Builder.Services;
        tayOs.AddIntegrationProvider(new(id, definition.Kind.Label)
        {
            Description = definition.Description,
            Capabilities = definition.Capabilities
        });
        services.AddSingleton(definition);
        services.TryAddKeyedSingleton<IAccountProvider, TProvider>(id);
        services.TryAddSingleton<UnreadableAccountWarnings>();
        services.AddSingleton(new AccountStoreRegistration(id, definition.CredentialFields is not null, (sp, user) =>
        {
            var store = ActivatorUtilities.CreateInstance<ProviderAccountStore<TRow>>(sp, id, user);
            store.ReadWarnings = sp.GetRequiredService<UnreadableAccountWarnings>();
            return store;
        }));
        tayOs.AddFeatureProvider<IUserFeatureContext, UserAccountStoresLink>(UserAccountStoresLink.Order);
        services.AddSingleton(ProviderAccountStateQuery.For<TRow>(id));
        if (metadata is not null)
        {
            services.TryAddKeyedSingleton(id, metadata);
        }
        foreach (var handler in Handlers<AccountProviderDefinition>(tayOs, AccountProviderHandlersKey).ToArray())
        {
            handler(definition);
        }
        return tayOs;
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
