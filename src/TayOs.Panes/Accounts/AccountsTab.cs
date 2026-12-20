using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Models;

namespace TayOs.Components.Panes.Accounts;

public sealed class AccountsTab : ControlPane
{
    [Inject] private IAccountsPaneSource Connections { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<AccountsTab> Logger { get; set; } = default!;

    private PaneAccount[] _accounts = [];
    private bool _loading = true;
    private bool _unavailable;
    private int _loadVersion;

    protected override string? Badge => _accounts.Length > 0 ? $"{_accounts.Length} connected" : null;

    protected override Task OnInitializedAsync()
    {
        Watch(ChangeTopic.Account(), LoadAsync);
        return LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return PaneControl.For<ConnectAccountActions, IReadOnlyList<AccountProvider>>(
            "connect-providers", PaneRegion.CommandActions, Connections.EnabledProviders);
        if (Context.AccountsOutcome is { } outcome && AccountsOutcomes.Message(outcome) is not null)
        {
            yield return PaneControl.For<AccountsOutcome, string>("account-outcome", PaneRegion.Intro, outcome);
        }

        yield return (_loading, _unavailable, _accounts.Length) switch
        {
            (true, _, _) => new PaneStateControl("loading-accounts", PaneRegion.Main, PaneStateKind.Loading, "Loading connected accounts…"),
            (_, true, _) => new PaneStateControl("unavailable", PaneRegion.Main, PaneStateKind.Notice, "Connected accounts are temporarily unavailable."),
            (_, _, 0) => new PaneStateControl("no-accounts", PaneRegion.Main, PaneStateKind.Empty, "No accounts connected."),
            _ => PaneControl.For<AccountList, IReadOnlyList<PaneAccount>>("connected-accounts", PaneRegion.Main,
                _accounts.Select(account => account.Alias == Context.ChangeAccessAlias && Context.AddAccess is { } access
                    && account.Provider?.Areas.Any(area => area.Access == access) == true
                    ? account with { AddAccess = access }
                    : account).ToArray())
        };
        yield return PaneControl.For<AccountsAbout>("about-connections", PaneRegion.Main);
    }

    private async Task LoadAsync()
    {
        // The initial read can overlap a watched reload; only the latest read updates the pane.
        var version = ++_loadVersion;
        try
        {
            var accounts = await Connections.ListAsync(Lifetime);
            if (IsCurrent())
            {
                _accounts = accounts;
                _unavailable = false;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (Failures.IsTransient(exception))
        {
            Logger.LogWarning("Could not load connected accounts.");
            if (IsCurrent())
            {
                _unavailable = true;
            }
        }
        finally
        {
            if (IsCurrent())
            {
                _loading = false;
            }
        }

        bool IsCurrent() => version == _loadVersion && !Lifetime.IsCancellationRequested;
    }
}
