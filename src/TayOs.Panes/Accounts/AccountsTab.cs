using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Mail;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Accounts;

public sealed class AccountsTab : ControlPane
{
    private const string AddAccountId = "add-account";

    [Inject] private IAccountsPaneSource Connections { get; set; } = default!;
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<AccountsTab> Logger { get; set; } = default!;
    [Inject] private IServiceProvider Services { get; set; } = default!;

    private ICalendarPaneSource? _calendarSource;
    private bool _hasFolderSelection;
    private PaneAccount[] _accounts = [];
    private Dictionary<string, CalendarAccount> _calendars = [];
    private bool _calendarBusy;
    private AccountCalendarError? _calendarError;
    private bool _calendarsUnavailable;
    private int _calendarLoadVersion;
    private int _calendarFailures;
    private bool _loading = true;
    private bool _unavailable;
    private bool _addingAccount;
    private int _loadVersion;

    protected override string? Badge => _accounts.Length > 0 ? $"{_accounts.Length} connected" : null;

    protected override Task OnInitializedAsync()
    {
        // Calendar selection is offered only when the Calendar feature is enabled.
        _calendarSource = Services.GetService<ICalendarPaneSource>();
        _hasFolderSelection = Services.GetService<IMailFolderSelection>() is not null;
        Watch(ChangeTopic.Account(), LoadAsync);
        if (_calendarSource is not null)
            Watch(CalendarChangeTopics.Calendar(), LoadCalendarsAsync);
        return Task.WhenAll(LoadAsync(), LoadCalendarsAsync());
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        var providers = Connections.EnabledProviders;
        var addAccount = new PaneButton("Add account", Bind(true, SetAddingAccountAsync));
        if (providers.Count > 0)
        {
            yield return new PaneButtonControl("add-account-button", PaneRegion.CommandActions,
                new("Add account", Bind(!_addingAccount, SetAddingAccountAsync))
                { Icon = "+ ", Accent = true, Controls = _addingAccount ? AddAccountId : null, Expanded = _addingAccount });
        }
        if (Context.AccountsOutcome is { } outcome && AccountsOutcomes.Message(outcome) is not null)
        {
            yield return PaneControl.For<AccountsOutcome, string>("account-outcome", PaneRegion.Intro, outcome);
        }

        if (_addingAccount && providers.Count > 0)
        {
            yield return PaneControl.For<ConnectAccountActions, ConnectAccountActions.Data>("connect-providers", PaneRegion.Main,
                new(AddAccountId, providers, Bind(false, SetAddingAccountAsync)));
        }

        yield return (_loading, _unavailable, _accounts.Length) switch
        {
            (true, _, _) => new PaneStateControl("loading-accounts", PaneRegion.Main, PaneStateKind.Loading, "Loading connected accounts…"),
            (_, true, _) => new PaneStateControl("unavailable", PaneRegion.Main, PaneStateKind.Notice, "Connected accounts are temporarily unavailable."),
            (_, _, 0) => new PaneStateControl("no-accounts", PaneRegion.Main, PaneStateKind.Empty,
                providers.Count == 0 ? "No accounts connected. No providers are configured for new connections." : "No accounts connected.",
                providers.Count > 0 && !_addingAccount ? addAccount : null),
            _ => PaneControl.For<AccountList, AccountListData>("connected-accounts", PaneRegion.Main,
                new([.. _accounts.Select(WithAttention)], _calendars, _calendarBusy, _calendarError, Handle<AccountCalendarChange>(SetIncludedAsync))
                { FolderContext = _hasFolderSelection ? Context : null })
        };
        if (_calendarsUnavailable)
        {
            yield return new PaneStateControl("calendars-unavailable", PaneRegion.Intro, PaneStateKind.Notice,
                "Calendar settings are temporarily unavailable.", new("Try again", Handle(LoadCalendarsAsync)));
        }

        yield return PaneControl.For<AccountsAbout>("about-connections", PaneRegion.Main);
    }

    private Task SetAddingAccountAsync(bool open)
    {
        _addingAccount = open;
        return Task.CompletedTask;
    }

    private PaneAccount WithAttention(PaneAccount account)
    {
        if (account.Alias == Context.ChangeAccessAlias && Context.AddAccess is { } access
            && account.Provider?.Areas.Any(area => area.Access == access) == true)
        {
            account = account with { AddAccess = access };
        }
        var latest = Context.WorkItems.Where(item => item.ConnectionAlias == account.Alias).MaxBy(item => item.UpdatedAt);
        return latest is { Status: WorkItemStatus.Reconnect } ? account with { NeedsReconnect = true } : account;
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
