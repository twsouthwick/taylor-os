using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TayOs.Services;

internal static class ConnectedAccountScopeExtensions
{
    public static IServiceCollection AddConnectedAccountScopes(this IServiceCollection services, string provider,
        ConnectedAccountCapabilities capability, ConnectedAccountScopeUse use, params string[] scopes) =>
        services.AddConnectedAccountScopes(provider, capability, use, null, scopes);

    /// <summary>Adds scopes that <paramref name="feature"/> needs on top of its capability's, so only grants with them bind it.</summary>
    public static IServiceCollection AddConnectedAccountScopes(this IServiceCollection services, string provider,
        ConnectedAccountCapabilities capability, ConnectedAccountScopeUse use, Type? feature, params string[] scopes)
    {
        if (capability is not (ConnectedAccountCapabilities.Mail or ConnectedAccountCapabilities.Calendar) || scopes.Length == 0)
        {
            throw new ArgumentException("Register one capability with at least one scope.", nameof(scopes));
        }
        services.Configure<ConnectedAccountScopeOptions>(options => options.Add(provider, capability, use, feature, scopes));
        return services;
    }
}

/// <summary>Answers scope questions for the connect flow and feature binding from the scopes components registered.</summary>
internal sealed class ConnectedAccountScopes(IOptions<ConnectedAccountScopeOptions> options)
{
    /// <summary>The capability each account feature reads with. Other features are never bound.</summary>
    private static readonly Dictionary<Type, ConnectedAccountCapabilities> FeatureCapabilities = new()
    {
        [typeof(IInboxChangesFeature)] = ConnectedAccountCapabilities.Mail,
        [typeof(IConversationFeature)] = ConnectedAccountCapabilities.Mail,
        [typeof(IMessageLinkFeature)] = ConnectedAccountCapabilities.Mail,
        [typeof(ICalendarReadFeature)] = ConnectedAccountCapabilities.Calendar,
        [typeof(ICalendarWriteFeature)] = ConnectedAccountCapabilities.Calendar,
    };

    /// <summary>Features that need scopes a component registered for them, not only their capability's.</summary>
    private static readonly HashSet<Type> FeaturesWithOwnScopes = [typeof(ICalendarWriteFeature)];

    private readonly ConnectedAccountScopeRequest[] _requests = [.. options.Value.Requests];

    /// <summary>
    /// True when <paramref name="grant"/> may have <paramref name="feature"/>: the grant includes the feature's capability, a
    /// registered component uses it, and any scopes registered for the feature itself are part of that capability. Cleanup
    /// moves also need the owner to have enabled cleanup and a component to have registered its scope. Stored grants don't
    /// keep their scope list, so this relies on a capability having been recorded only when all of its registered scopes
    /// were granted; a grant from before a component was registered fails at the provider and needs a reconnect.
    /// </summary>
    public bool Allows(AccountGrant grant, Type feature)
    {
        if (feature == typeof(IMailMoveFeature))
        {
            return grant.CleanupEnabled && Allows(grant, ConnectedAccountCapabilities.Mail) && Cleanup(grant.Provider).Length > 0;
        }

        if (FeatureCapabilities.TryGetValue(feature, out var capability))
        {
            return Allows(grant, capability) && (!FeaturesWithOwnScopes.Contains(feature)
                || _requests.Any(request => request.Provider == grant.Provider && request.Feature == feature
                    && request.Capability == capability && request.Use != ConnectedAccountScopeUse.Cleanup));
        }

        return _requests.Any(request => request.Provider == grant.Provider && request.Feature == feature
            && request.Use != ConnectedAccountScopeUse.Cleanup && Allows(grant, request.Capability));
    }

    private bool Allows(AccountGrant grant, ConnectedAccountCapabilities capability) =>
        grant.Capabilities.HasFlag(capability) && Supports(grant.Provider, capability);

    /// <summary>Everything an ordinary connect or reconnect asks for: the sign-in scopes and every required and optional scope.</summary>
    public string[] Requested(ConnectedAccountRegistration registration) =>
        [.. registration.Provider.SignInScopes.Concat(Select(registration.ProviderId, use: u => u != ConnectedAccountScopeUse.Cleanup)).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// What a mail-only connect or reconnect asks for: the sign-in and required scopes, for owners who can't or won't
    /// grant the optional ones (a declined combined consent returns no grant at all).
    /// </summary>
    public string[] RequiredOnly(ConnectedAccountRegistration registration) =>
        [.. registration.Provider.SignInScopes.Concat(Select(registration.ProviderId, use: u => u == ConnectedAccountScopeUse.Required)).Distinct(StringComparer.Ordinal)];

    /// <summary>True when a mail-only connect would ask for less than an ordinary one.</summary>
    public bool HasOptional(string provider) => Select(provider, use: u => u == ConnectedAccountScopeUse.Optional).Length > 0;

    /// <summary>The extra scopes the explicit enable-cleanup flow asks for. Empty when no component needs them.</summary>
    public string[] Cleanup(string provider) => Select(provider, use: u => u == ConnectedAccountScopeUse.Cleanup);

    /// <summary>True when a registered component needs <paramref name="capability"/> from this provider.</summary>
    public bool Supports(string provider, ConnectedAccountCapabilities capability) =>
        Select(provider, capability, u => u != ConnectedAccountScopeUse.Cleanup).Length > 0;

    public bool HasRequiredScopes(JsonElement response, ConnectedAccountRegistration registration, bool cleanup)
    {
        var required = Select(registration.ProviderId, use: u => u == ConnectedAccountScopeUse.Required
            || (cleanup && u == ConnectedAccountScopeUse.Cleanup));
        if (!response.TryGetProperty("scope", out _))
        {
            // OAuth allows omitting scope only when it matches the request, but the cleanup upgrade must show its write scope.
            return !cleanup;
        }
        return Grants(response, registration.ProviderId, required);
    }

    /// <summary>
    /// What the grant lets Taylor OS read: each capability whose required and optional scopes were all granted. A grant
    /// that omits its scope list was granted as requested, so <paramref name="requested"/> stands in for it.
    /// </summary>
    public ConnectedAccountCapabilities GetCapabilities(JsonElement response, string provider, IReadOnlyCollection<string> requested)
    {
        var capabilities = ConnectedAccountCapabilities.None;
        foreach (var capability in new[] { ConnectedAccountCapabilities.Mail, ConnectedAccountCapabilities.Calendar })
        {
            var scopes = Select(provider, capability, u => u != ConnectedAccountScopeUse.Cleanup);
            if (scopes.Length > 0 && (response.TryGetProperty("scope", out _)
                ? Grants(response, provider, scopes) : scopes.All(scope => requested.Contains(scope))))
            {
                capabilities |= capability;
            }
        }
        return capabilities;
    }

    private string[] Select(string provider, ConnectedAccountCapabilities? capability = null,
        Func<ConnectedAccountScopeUse, bool>? use = null) =>
        [.. _requests.Where(r => r.Provider == provider && (capability is null || r.Capability == capability) && (use?.Invoke(r.Use) ?? true))
            .SelectMany(r => r.Scopes).Distinct(StringComparer.Ordinal)];

    private static bool Grants(JsonElement response, string provider, string[] required)
    {
        if (!response.TryGetProperty("scope", out var value) || value.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        var granted = value.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return required.All(scope => granted.Contains(scope, StringComparer.Ordinal)
            || (provider == ConnectedAccountSettings.Graph
                && granted.Contains($"https://graph.microsoft.com/{scope}", StringComparer.Ordinal)));
    }
}
