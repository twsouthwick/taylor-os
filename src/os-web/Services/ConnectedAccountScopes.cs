using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TayOs.Services;

/// <summary>How the connect flow treats a component's delegated scopes.</summary>
internal enum ConnectedAccountScopeUse
{
    /// <summary>Requested at every connect and reconnect; a grant without them is not saved.</summary>
    Required,

    /// <summary>Requested at every connect and reconnect; a grant without them still connects, without that capability.</summary>
    Optional,

    /// <summary>Requested only by the explicit per-connection enable-cleanup flow, which fails unless they are granted.</summary>
    Cleanup,
}

/// <summary>Delegated scopes one component needs from one provider, and the capability they give a connection.</summary>
internal sealed record ConnectedAccountScopeRequest(
    string Provider, ConnectedAccountCapabilities Capability, ConnectedAccountScopeUse Use, IReadOnlyList<string> Scopes);

/// <summary>
/// The delegated scopes components need from connected accounts. Each component adds its own with
/// <see cref="ConnectedAccountScopeExtensions.AddConnectedAccountScopes"/> when it is registered, so the consent asks for
/// exactly what the registered features use.
/// </summary>
internal sealed class ConnectedAccountScopeOptions
{
    public List<ConnectedAccountScopeRequest> Requests { get; } = [];
}

internal static class ConnectedAccountScopeExtensions
{
    public static IServiceCollection AddConnectedAccountScopes(this IServiceCollection services, string provider,
        ConnectedAccountCapabilities capability, ConnectedAccountScopeUse use, params string[] scopes)
    {
        if (capability is not (ConnectedAccountCapabilities.Mail or ConnectedAccountCapabilities.Calendar) || scopes.Length == 0)
        {
            throw new ArgumentException("Register one capability with at least one scope.", nameof(scopes));
        }
        services.Configure<ConnectedAccountScopeOptions>(options => options.Requests.Add(new(provider, capability, use, scopes)));
        return services;
    }
}

/// <summary>Answers scope questions for the connect flow from the scopes components registered.</summary>
internal sealed class ConnectedAccountScopes(IOptions<ConnectedAccountScopeOptions> options)
{
    private readonly ConnectedAccountScopeRequest[] _requests = [.. options.Value.Requests];

    /// <summary>Everything an ordinary connect or reconnect asks for: the sign-in scopes and every required and optional scope.</summary>
    public string[] Requested(ConnectedAccountRegistration registration) =>
        [.. registration.Scopes.Concat(Select(registration.Provider, use: u => u != ConnectedAccountScopeUse.Cleanup)).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// What a mail-only connect or reconnect asks for: the sign-in and required scopes, for owners who can't or won't
    /// grant the optional ones (a declined combined consent returns no grant at all).
    /// </summary>
    public string[] RequiredOnly(ConnectedAccountRegistration registration) =>
        [.. registration.Scopes.Concat(Select(registration.Provider, use: u => u == ConnectedAccountScopeUse.Required)).Distinct(StringComparer.Ordinal)];

    /// <summary>True when a mail-only connect would ask for less than an ordinary one.</summary>
    public bool HasOptional(string provider) => Select(provider, use: u => u == ConnectedAccountScopeUse.Optional).Length > 0;

    /// <summary>The extra scopes the explicit enable-cleanup flow asks for. Empty when no component needs them.</summary>
    public string[] Cleanup(string provider) => Select(provider, use: u => u == ConnectedAccountScopeUse.Cleanup);

    /// <summary>True when a registered component needs <paramref name="capability"/> from this provider.</summary>
    public bool Supports(string provider, ConnectedAccountCapabilities capability) =>
        Select(provider, capability, u => u != ConnectedAccountScopeUse.Cleanup).Length > 0;

    /// <summary>True when a registered component asked for <paramref name="scope"/> as part of <paramref name="capability"/>.</summary>
    public bool Includes(string provider, ConnectedAccountCapabilities capability, string scope) =>
        Select(provider, capability, u => u != ConnectedAccountScopeUse.Cleanup).Contains(scope, StringComparer.Ordinal);

    public bool HasRequiredScopes(JsonElement response, ConnectedAccountRegistration registration, bool cleanup)
    {
        var required = Select(registration.Provider, use: u => u == ConnectedAccountScopeUse.Required
            || (cleanup && u == ConnectedAccountScopeUse.Cleanup));
        if (!response.TryGetProperty("scope", out _))
        {
            // OAuth allows omitting scope only when it matches the request, but the cleanup upgrade must show its write scope.
            return !cleanup;
        }
        return Grants(response, registration.Provider, required);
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
