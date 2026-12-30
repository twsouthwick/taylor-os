using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Components.Panes.Layout;
using TayOs.Mail;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Accounts;

public sealed class AccountsTab : ControlPane
{
    private const string AddAccountId = "add-account";

    private IAccountsPaneSource Connections => RequireUserFeature<IAccountsPaneSource>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<AccountsTab> Logger { get; set; } = default!;

    private ICalendarPaneSource? _calendarSource;
    private bool _hasFolderSelection;
    private PaneAccount[] _accounts = [];
    private Dictionary<string, CalendarAccount> _calendars = [];
    private IReadOnlySet<string> _unsuccessfulSyncs = new HashSet<string>();
    private int _syncStatusLoadVersion;
    private bool _calendarBusy;
    private AccountCalendarError? _calendarError;
    private bool _calendarsUnavailable;
    private int _calendarLoadVersion;
    private int _calendarFailures;
    private bool _loading = true;
    private bool _unavailable;
    private int _loadVersion;

    protected override string? Badge => _accounts.Length > 0 ? $"{_accounts.Length} connected" : null;

    protected override Task OnInitializedAsync()
    {
        // Calendar selection is offered only when the Calendar feature is enabled.
        _calendarSource = User?.Features.Get<ICalendarPaneSource>();
        _hasFolderSelection = User?.Features.Get<IUserMail>() is not null;
        Watch(ChangeTopic.Account(), LoadAsync);
        if (_calendarSource is not null)
        {
            Watch(CalendarChangeTopics.Calendar(), LoadCalendarsAsync);
            Watch(ChangeTopic.Jobs, LoadSyncStatusesAsync);
        }
        return Task.WhenAll(LoadAsync(), LoadCalendarsAsync(), LoadSyncStatusesAsync());
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        var setup = Navigation?.Current == AccountSetupLinks.Destination ? Context.AccountSetup : null;
        var selectedProvider = setup is null ? null : Context.AccountSetupProvider;
        var providers = selectedProvider is null ? Connections.EnabledProviders
            : Connections.EnabledProviders.Where(provider => provider.ProviderId == selectedProvider).ToArray();
        var accounts = selectedProvider is null ? _accounts : _accounts.Where(account => account.ProviderId == selectedProvider).ToArray();
        var outcome = Context.AccountsOutcome;
        var succeeded = setup?.Unavailable != true && AccountsOutcomes.Succeeded(outcome);
        if (providers.Count > 0 && (setup is null || succeeded))
        {
            yield return new PaneButtonControl("add-account-button", PaneRegion.CommandActions,
                new("Add account", default)
                { Kind = PaneActionKind.Primary, Icon = "+ ", Href = selectedProvider is null
                    ? AccountSetupLinks.Open() : AccountSetupLinks.ForProvider(selectedProvider), SameTab = true });
        }
        if (setup?.Unavailable != true && outcome is not null && AccountsOutcomes.Message(outcome) is not null)
        {
            var openLabel = succeeded && setup?.Intent is { } intent
                && accounts.Any(account => !account.SavedSignInUnreadable && account.Provider is not null && account.Access.Contains(intent.ReadAccess))
                ? intent.OpenLabel : null;
            yield return PaneControl.For<AccountsOutcome, AccountsOutcome.Data>("account-outcome", PaneRegion.Intro,
                new(outcome, setup, openLabel));
        }

        var candidates = ChangeAccessCandidates(accounts, setup, succeeded);
        var target = candidates.FirstOrDefault(account => account.Alias == Context.ChangeAccessAlias);
        if (setup is not null && !succeeded)
        {
            var unavailable = Connections.UnavailableProviders.Where(provider => selectedProvider is null || provider.ProviderId == selectedProvider);
            yield return ConnectControls([.. providers, .. unavailable], setup, candidates);
        }

        yield return (_loading, _unavailable, accounts.Length) switch
        {
            (true, _, _) => new PaneStateControl("loading-accounts", PaneRegion.Main, PaneStateKind.Loading, "Loading connected accounts…"),
            (_, true, _) => new PaneStateControl("unavailable", PaneRegion.Main, PaneStateKind.Notice, "Connected accounts are temporarily unavailable."),
            (_, _, 0) => new PaneStateControl("no-accounts", PaneRegion.Main, PaneStateKind.Empty,
                providers.Count == 0 ? "No accounts connected. No providers are configured for new connections." : "No accounts connected."),
            _ => AccountControls(accounts, target, setup)
        };
        if (_calendarsUnavailable)
        {
            yield return new PaneStateControl("calendars-unavailable", PaneRegion.Intro, PaneStateKind.Notice,
                "Calendar settings are temporarily unavailable.", new("Try again", Handle(LoadCalendarsAsync)));
        }

        yield return PaneControl.For<AccountsAbout>("about-connections", PaneRegion.Main);
    }

    protected override IEnumerable<PaneControl> DescribeConnectionControls(ConnectionSelection selection)
    {
        var controls = DescribeControls().ToArray();
        var outcome = controls.Where(control => control.Id == "account-outcome");
        var calendars = controls.Where(control => control.Id == "calendars-unavailable");
        switch (selection.Kind)
        {
            case ConnectionDetailKind.Add:
                // The add route reads the setup query, so its outcome and the provider choices come from the list's own controls.
                // A contextual "Change access" link also targets one existing account, so its access chooser stays beside them.
                return [.. controls.Where(control => control.Id is "account-outcome" or "connect-providers"), .. ChangeAccessTarget()];
            case ConnectionDetailKind.Group:
                return [.. outcome, .. calendars, .. controls.Where(control => control.Id == "about-connections")];
        }

        PaneControl state = _loading || _unavailable
            ? controls.Single(control => control.Id is "loading-accounts" or "unavailable")
            : _accounts.FirstOrDefault(account => account.Alias == selection.ItemId) is { } account
                ? AccountControls([account], null, null)
                : new PaneStateControl("account-missing", PaneRegion.Detail, PaneStateKind.Notice, "This account is no longer available.");
        return [.. outcome, state, .. calendars];
    }

    private IEnumerable<PaneControl> ChangeAccessTarget()
    {
        if (Navigation?.Current != AccountSetupLinks.Destination || Context.AccountSetup is not { } setup || _loading)
            yield break;
        var provider = Context.AccountSetupProvider;
        var accounts = provider is null ? _accounts : _accounts.Where(account => account.ProviderId == provider).ToArray();
        var succeeded = !setup.Unavailable && AccountsOutcomes.Succeeded(Context.AccountsOutcome);
        if (ChangeAccessCandidates(accounts, setup, succeeded).FirstOrDefault(account => account.Alias == Context.ChangeAccessAlias) is { } target)
            yield return AccountControls([target], target, setup);
    }

    private PaneAccount[] ChangeAccessCandidates(PaneAccount[] accounts, AccountSetupContext? setup, bool succeeded) =>
        setup?.Intent is { } requested && !succeeded && !_unavailable
            ? accounts.Where(account => !account.SavedSignInUnreadable && account.ChangeAccessAction is not null && account.Provider is { } provider
                && Supports(provider, requested) && !account.Access.Contains(requested.ReadAccess)).ToArray()
            : [];

    private static PaneControl ConnectControls(IReadOnlyList<AccountProvider> providers, AccountSetupContext setup, PaneAccount[] candidates)
    {
        var choices = setup.Unavailable ? [] : setup.Intent is { } intent
            ? providers.Where(provider => Supports(provider, intent)).ToArray() : providers;
        return PaneControl.For<ConnectAccountActions, ConnectAccountActions.Data>("connect-providers", PaneRegion.Main,
            new(AddAccountId, choices, setup, candidates));
    }

    private PaneControl AccountControls(PaneAccount[] accounts, PaneAccount? target, AccountSetupContext? setup) =>
        PaneControl.For<AccountList, AccountListData>("connected-accounts", PaneRegion.Main,
            new([.. accounts.Select(account => WithAttention(account, target, setup))], _calendars, _calendarBusy, _calendarError,
                Handle<AccountCalendarChange>(SetIncludedAsync)) { FolderContext = _hasFolderSelection ? Context : null });

    private static bool Supports(AccountProvider provider, AccountSetupIntent intent) =>
        new ConnectedAccountAccess(provider.Areas.Select(area => area.Id)).Contains(intent.ReadAccess);

    private PaneAccount WithAttention(PaneAccount account, PaneAccount? target, AccountSetupContext? setup)
    {
        if (target?.Alias == account.Alias && setup?.Intent is { } intent)
        {
            account = account with { AddAccess = intent.ReadAccess, Setup = setup };
        }
        else if (setup is null && Context.AccountsOutcome == "change" && account.Alias == Context.ChangeAccessAlias
            && Context.AddAccess is { } access
            && account.Provider?.Areas.Any(area => access.Contains(area.Id)) == true)
        {
            account = account with { AddAccess = access };
        }
        if (account.Access.Contains(CalendarAccountAccess.Read) && _unsuccessfulSyncs.Contains(account.Alias))
        {
            account = account with { CalendarSyncWarning = "The latest calendar refresh did not complete." };
        }
        return account.Provider?.CredentialFields is null && LatestJobRequiresReconnect(Context.WorkItems, account.Alias)
            ? account with { NeedsReconnect = true }
            : account;
    }

    internal static bool LatestJobRequiresReconnect(IReadOnlyList<WorkItemProgress> jobs, string alias) =>
        jobs.Where(item => item.ConnectionAlias == alias).MaxBy(item => item.UpdatedAt) is { Status: WorkItemStatus.Reconnect };

    private async Task LoadSyncStatusesAsync()
    {
        if (_calendarSource is not { } source) return;
        var version = ++_syncStatusLoadVersion;
        try
        {
            var unsuccessful = await source.ReadUnsuccessfulSyncsAsync(Lifetime);
            if (version == _syncStatusLoadVersion && !Lifetime.IsCancellationRequested)
                _unsuccessfulSyncs = unsuccessful;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (Failures.IsTransient(exception) || Failures.IsSavedDataUnavailable(exception))
        {
            Logger.LogWarning("Could not load calendar refresh statuses ({FailureType}).", exception.GetType().Name);
        }
    }

    private async Task LoadCalendarsAsync()
    {
        if (_calendarSource is not { } source) return;
        var version = ++_calendarLoadVersion;
        try
        {
            var calendars = await source.ReadAsync(Lifetime);
            if (version == _calendarLoadVersion && !Lifetime.IsCancellationRequested)
            {
                _calendars = calendars.ToDictionary(account => account.Id);
                _calendarsUnavailable = false;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (Failures.IsTransient(exception) || Failures.IsSavedDataUnavailable(exception))
        {
            Logger.LogWarning("Could not load saved calendars ({FailureType}).", exception.GetType().Name);
            // Keep any previously loaded settings and say why the rest may be missing.
            if (version == _calendarLoadVersion && !Lifetime.IsCancellationRequested)
                _calendarsUnavailable = true;
        }
    }

    private async Task SetIncludedAsync(AccountCalendarChange change)
    {
        if (_calendarSource is not { } source || _calendarBusy) return;
        _calendarBusy = true;
        _calendarError = null;
        try
        {
            if (await source.SetIncludedAsync(change.Alias, change.CalendarId, change.Included, Lifetime))
            {
                // Ignore earlier in-flight reads that may still contain the previous selection.
                _calendarLoadVersion++;
                if (_calendars.GetValueOrDefault(change.Alias) is { } account)
                {
                    if (change.Included) account.Excluded.Remove(change.CalendarId);
                    else account.Excluded.Add(change.CalendarId);
                }
            }
            else
            {
                _calendarError = new(change.Alias, "This calendar is no longer available.", ++_calendarFailures);
                await LoadCalendarsAsync();
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (Failures.IsTransient(exception) || Failures.IsSavedDataUnavailable(exception))
        {
            Logger.LogWarning("Could not save the calendar selection ({FailureType}).", exception.GetType().Name);
            _calendarError = new(change.Alias, "The calendar selection couldn't be saved. Try again.", ++_calendarFailures);
            await LoadCalendarsAsync();
        }
        finally
        {
            _calendarBusy = false;
        }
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
