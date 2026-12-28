using Microsoft.AspNetCore.WebUtilities;
using TayOs.Accounts;

namespace TayOs.Components.Panes;

/// <summary>Read access a pane can use, and why a user might choose to grant it.</summary>
public sealed record AccountSetupIntent(ConnectedAccountAccess ReadAccess, string Reason, string OpenLabel);

public sealed record AccountSetupContext(string? IntentKey, AccountSetupIntent? Intent, string? ReturnTo, string? FeatureHref)
{
    public bool Unavailable => IntentKey is not null && Intent is null;
    public string BackLink => "./" + (ReturnTo ?? AccountSetupLinks.AccountsPath) + "#dashboard-heading";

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
    public const string Section = "accounts";
    public const string AccountsPath = SettingsPaneView.PaneId + "/" + Section;
    public const string AddSection = "add";
    public const string AddPath = AccountsPath + "/" + AddSection;
    public static PaneDestination AccountsDestination { get; } = SettingsPaneView.Destination(Section);
    public static PaneDestination Destination { get; } = SettingsPaneView.Destination(Section, AddSection);
    public static string AccountAnchor(string alias) => $"account-{alias}";

    public static string Open(string? intent = null, string? returnTo = null, string? account = null) =>
        QueryHelpers.AddQueryString("./" + AddPath, new Dictionary<string, string?>
        {
            ["intent"] = intent,
            ["returnTo"] = returnTo,
            ["account"] = account,
        });

    public static string ForProvider(string providerId) =>
        QueryHelpers.AddQueryString("./" + AddPath, "provider", providerId);

    public static PaneButton Action(string intent, string? returnTo = null) =>
        new("Connect an account", default) { Href = Open(intent, returnTo ?? intent), SameTab = true };
}
