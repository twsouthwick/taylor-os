using Microsoft.AspNetCore.WebUtilities;
using TayOs.Accounts;

namespace TayOs.Components.Panes;

/// <summary>Read access a pane can use, and why a user might choose to grant it.</summary>
public sealed record AccountSetupIntent(ConnectedAccountAccess ReadAccess, string Reason, string OpenLabel);

public sealed record AccountSetupContext(string? IntentKey, AccountSetupIntent? Intent, string? ReturnTo, string? FeatureHref)
{
    public bool FromChooser { get; init; }
    public bool Unavailable => IntentKey is not null && Intent is null;
    public string BackLink => (ReturnTo is { } returnTo ? "./" + returnTo : ConnectionRoutes.Href(ConnectionRoutes.List)) + "#dashboard-heading";

    public static AccountSetupContext Read(PaneRoutes routes, string? intent, string? returnTo)
    {
        var match = routes.FindAccountSetupIntent(intent);
        return new(intent, match, AllowedReturn(routes, returnTo), match is not null ? routes.Href(new(intent!)) : null);
    }

    private static string? AllowedReturn(PaneRoutes routes, string? path)
    {
        if (path is not { Length: <= 2048 } || path.Contains('?') || path.Contains('#')
            || routes.Match(path) is not { } destination || destination == AccountSetupLinks.Destination)
            return null;

        return path.Length == 0 ? "" : routes.Href(destination)?[2..];
    }
}

public static class AccountSetupLinks
{
    /// <summary>The Accounts group's ID in Settings › Connections.</summary>
    public const string Section = "accounts";

    /// <summary>The Accounts group in Connections, where account outcomes without a selected account appear.</summary>
    public static PaneDestination AccountsDestination { get; } = ConnectionRoutes.Group(Section);

    /// <summary>The add-account flow in Connections.</summary>
    public static PaneDestination Destination { get; } = ConnectionRoutes.Add(Section);

    public static PaneDestination Account(string alias) => ConnectionRoutes.Item(Section, alias);

    public static string AccountsHref => ConnectionRoutes.Href(AccountsDestination);

    /// <summary>The add-account flow's path relative to the app base, without the leading <c>./</c>.</summary>
    public static string AddPath => ConnectionRoutes.Href(Destination)[2..];

    /// <summary>One account's detail in Connections.</summary>
    public static string AccountHref(string alias) => ConnectionRoutes.Href(Account(alias));

    public static string AccountAnchor(string alias) => $"account-{alias}";

    public static string Open(string? intent = null, string? returnTo = null, string? account = null) =>
        QueryHelpers.AddQueryString(ConnectionRoutes.Href(Destination), new Dictionary<string, string?>
        {
            ["intent"] = intent,
            ["returnTo"] = returnTo,
            ["account"] = account,
        });

    public static string ForProvider(string providerId) =>
        QueryHelpers.AddQueryString(ConnectionRoutes.Href(Destination), "provider", providerId);

    public static PaneButton Action(string intent, string? returnTo = null) =>
        new("Connect an account", default) { Href = Open(intent, returnTo ?? intent), SameTab = true };
}
