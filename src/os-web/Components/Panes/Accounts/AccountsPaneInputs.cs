using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Mail;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Components.Panes.Accounts;

internal static class AccountsPaneInputs
{
    internal static IServiceCollection AddAccountsPaneInputs(this IServiceCollection services)
    {
        services.AddOptions<ConnectedAccountScopeOptions>();
        services.TryAddSingleton<ConnectedAccountScopes>();
        services.TryAddSingleton(provider =>
        {
            var scopes = provider.GetRequiredService<ConnectedAccountScopes>();
            var definitions = provider.GetServices<AccountProviderDefinition>().ToArray();
            var configured = provider.GetService<ConnectedAccountSettings>() is { } settings
                ? BuildProviders(settings, scopes) : new Dictionary<string, AccountProvider>();
            return new AccountPaneProviders(configured)
            {
                Registered = definitions.Select(definition => definition.Kind.Id).ToHashSet(StringComparer.Ordinal),
                Unavailable = [.. definitions.Where(definition => !configured.ContainsKey(definition.Kind.Id)).Select(definition =>
                    new AccountProvider(definition.Kind.Label, "", Areas(scopes, definition.Kind.Id), [])
                    {
                        ProviderId = definition.Kind.Id,
                        AccountTypeHint = definition.Kind.AccountTypeHint,
                        UnavailableReason = "New connections are not configured on this server.",
                    })],
            };
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectionGroup, AccountConnectionGroup>());
        return services.AddSettingsSection<AccountsSection>();

        static Dictionary<string, AccountProvider> BuildProviders(ConnectedAccountSettings settings, ConnectedAccountScopes scopes)
        {
            var providers = settings.Enabled
                .Where(provider => scopes.Supported(provider.ProviderId) != ConnectedAccountAccess.None)
                .ToDictionary(provider => provider.ProviderId, provider => new AccountProvider(provider.Provider.Kind.Label,
                    $"{ConnectedAccountOAuth.RoutePrefix}/{provider.ProviderId}/connect",
                    Areas(scopes, provider.ProviderId),
                    provider.Provider.SignInScopes, provider.Provider.PermissionsUrl)
                {
                    ProviderId = provider.ProviderId,
                    PersonalPermissionsUrl = provider.Provider.PersonalPermissionsUrl,
                    SignInService = provider.Provider.Kind.Service,
                    AccountTypeHint = provider.Provider.Kind.AccountTypeHint
                });
            foreach (var provider in settings.CredentialProviders.Where(provider => scopes.Supported(provider.Kind.Id) != ConnectedAccountAccess.None))
            {
                providers.Add(provider.Kind.Id, new AccountProvider(provider.Kind.Label, $"{CredentialPrefix}/{provider.Kind.Id}/connect",
                    Areas(scopes, provider.Kind.Id), [])
                {
                    ProviderId = provider.Kind.Id,
                    AccountTypeHint = provider.Kind.AccountTypeHint,
                    CredentialFields = provider.CredentialFields,
                    RequireExplicitAccessSelection = provider.RequireExplicitAccessSelection
                });
            }
            return providers;
        }

        static AccountAccessArea[] Areas(ConnectedAccountScopes scopes, string provider) =>
            [.. scopes.Areas(provider).Select(area => new AccountAccessArea(area.Definition, area.Scopes, area.IncludesWriteAccess)
            {
                GrantOnly = !scopes.SupportsArea(provider, area.Definition.Id, includeGrantOnly: false)
            })];
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            var user = context.Host;
            if (context.Services.GetService<ConnectedAccountSettings>() is { } settings)
            {
                user.Features.Set<IAccountsPaneSource>(new AccountsPaneSource(settings,
                    context.Services.GetRequiredService<AccountPaneProviders>(), user));
                user.Features.Set<IAccountFolderTree>(new AccountFolderTree(user));
            }
        }
    }

    private const string CredentialPrefix = ConnectedAccountOAuth.RoutePrefix + CredentialAccountEndpoints.RouteSegment;

    private sealed class AccountsPaneSource(ConnectedAccountSettings settings, AccountPaneProviders providers, ITayOsUser user) : IAccountsPaneSource
    {
        public IReadOnlyList<AccountProvider> EnabledProviders => [.. providers.ById.Values];
        public IReadOnlyList<AccountProvider> UnavailableProviders => providers.Unavailable;

        public async Task<PaneAccount[]> ListAsync(CancellationToken ct)
        {
            var accounts = await user.ReadAccountsAsync(ct);
            var bound = accounts.Where(account => account.Features.Get<LocalAccount>() is null).Select(account =>
            {
                var provider = providers.ById.GetValueOrDefault(account.Provider.Id);
                var prefix = provider?.CredentialFields is null ? ConnectedAccountOAuth.RoutePrefix : CredentialPrefix;
                var changeAccess = provider is null ? null : $"{prefix}/{account.Provider.Id}/reconnect/{account.Alias}";
                var unreadable = account.Features.Get<AccountGrantUnreadable>();
                return new PaneAccount(account.Alias, account.DisplayName, account.Provider.Label, changeAccess,
                    $"{ConnectedAccountOAuth.RoutePrefix}/remove/{account.Alias}", unreadable?.PreviousAccess ?? account.Access, provider)
                {
                    ProviderId = account.Provider.Id,
                    NeedsReconnect = unreadable is not null || account.Features.Get<AccountCredentialUpdateRequired>() is not null,
                    KeyCredential = account.Features.Get<AccountKeyCredential>(),
                    SavedSignInUnreadable = unreadable is not null,
                    UsesUnencryptedHttp = account.Features.Get<AccountCredentialUsesHttp>() is not null,
                    CheckConnectionAction = account.Features.Get<ICredentialConnectionCheck>() is not null
                        ? $"{CredentialPrefix}/check/{account.Alias}" : null,
                    PreviousAccessAreas = providers.Unavailable.FirstOrDefault(item => item.ProviderId == account.Provider.Id)?.Areas
                };
            });
            var unavailable = user.Features.GetAll<AccountProviderUnavailable>()
                .Where(account => user.Account(account.Alias) is null)
                .Select(account => new PaneAccount(account.Alias, account.DisplayName,
                    account.DisabledProviderName is { } disabled ? $"{disabled} (unavailable)"
                        : settings.Kind(account.ProviderId)?.Label ?? account.ProviderId, null,
                    $"{ConnectedAccountOAuth.RoutePrefix}/remove/{account.Alias}", account.Access, null)
                {
                    ProviderId = account.ProviderId,
                    PreviousAccessAreas = providers.ById.GetValueOrDefault(account.ProviderId)?.Areas
                        ?? providers.Unavailable.FirstOrDefault(item => item.ProviderId == account.ProviderId)?.Areas
                });
            return [.. bound, .. unavailable];
        }
    }

    private sealed class AccountFolderTree(ITayOsUser user) : IAccountFolderTree
    {
        public async Task<IReadOnlyList<MailFolder>?> ListSnapshotAsync(string alias, CancellationToken ct) =>
            (await user.ReadAccountAsync(alias, ct))?.Folders is { } folders ? await folders.ListTreeAsync(ct) : null;

        public async Task<IReadOnlySet<string>> FindAncestorsAsync(string alias, IReadOnlySet<string> watched, IReadOnlySet<string> roots,
            CancellationToken ct)
        {
            HashSet<string> branches = new(StringComparer.Ordinal);
            if (watched.IsSubsetOf(roots) || (await user.ReadAccountAsync(alias, ct))?.Folders is not { } folders)
                return branches;

            var known = new Dictionary<string, MailFolder?>(StringComparer.Ordinal);
            foreach (var id in watched)
            {
                var path = new HashSet<string>(StringComparer.Ordinal);
                var current = id;
                while (!roots.Contains(current) && !branches.Contains(current))
                {
                    if (!known.TryGetValue(current, out var folder))
                        known[current] = folder = await folders.GetAsync(current, ct);
                    if (folder?.ParentId is not { } parent || !path.Add(parent))
                        break;
                    current = parent;
                }
                if (roots.Contains(current) || branches.Contains(current))
                    branches.UnionWith(path);
            }
            return branches;
        }
    }
}
