using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Media;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Media;

/// <summary>
/// Shows each account's continue-watching titles and every library's recently added titles. It reads the server when it
/// opens and on Refresh, keeps the result only here, and has no playback controls.
/// </summary>
public sealed class MediaTab : ControlPane
{
    private IMediaPaneInputs Inputs => RequireUserFeature<IMediaPaneInputs>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;
    [Inject] private ILogger<MediaTab> Logger { get; set; } = default!;

    private MediaPaneData? _data;
    private bool _loading, _loadFailed;
    private int _loadVersion;

    protected override async Task OnInitializedAsync()
    {
        Watch([ChangeTopic.Account(), IUserProviders.Changed], LoadAsync);
        await LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (_loadFailed)
        {
            yield return new PaneStateControl("media-load-failed", PaneRegion.Main, PaneStateKind.Error,
                "Media is temporarily unavailable.", new("Try again", Handle(LoadAsync)));
            yield break;
        }
        if (_data is not { } data)
        {
            yield return new PaneStateControl("media-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading media…");
            yield break;
        }

        foreach (var gap in data.MissingAccess)
            yield return new PaneStateControl($"media-access-{gap.Alias}", PaneRegion.Top, PaneStateKind.Notice,
                $"{gap.DisplayName} doesn't have Media access.", AccountSetupLinks.Action(MediaPaneView.PaneId));
        if (data.Accounts.Count == 0)
        {
            if (data.MissingAccess.Count == 0)
                yield return new PaneStateControl("media-no-accounts", PaneRegion.Main, PaneStateKind.Empty,
                    "No accounts with Media access are connected.", AccountSetupLinks.Action(MediaPaneView.PaneId));
            yield break;
        }

        yield return new PaneButtonControl("media-refresh", PaneRegion.CommandActions, new("Refresh", Handle(LoadAsync))
        {
            Kind = PaneActionKind.Refresh, Busy = _loading, Disabled = _loading, AccessibleLabel = "Refresh media"
        });

        var labelAccounts = data.Accounts.Count > 1;
        foreach (var account in data.Accounts)
        {
            var alias = account.Alias;
            string Label(string title) => labelAccounts ? $"{title} · {account.DisplayName}" : title;

            if (account.Status == MediaSourceStatus.Reconnect)
            {
                yield return new PaneStateControl($"media-status-{alias}", PaneRegion.Top, PaneStateKind.Error,
                    $"{account.DisplayName}: The server rejected the saved sign-in. Reconnect it in Accounts.",
                    new("Update in Accounts", default) { Href = Routes.Href(AccountSetupLinks.Account(alias)), SameTab = true });
                continue;
            }
            if (account.Status == MediaSourceStatus.Unavailable)
                yield return new PaneStateControl($"media-status-{alias}", PaneRegion.Top, PaneStateKind.Error,
                    $"{account.DisplayName}: The media server couldn't be reached. Some titles may be missing.");

            var continueId = $"media-continue-{alias}";
            yield return PaneControl.For<MediaShelf, MediaShelfModel>(continueId, PaneRegion.Main,
                new(Label("Continue watching"), $"{continueId}-title", alias, account.ContinueWatching,
                    "Nothing to continue watching."));

            foreach (var library in account.Libraries)
            {
                var id = $"media-library-{alias}-{library.Library.Id}";
                yield return PaneControl.For<MediaShelf, MediaShelfModel>(id, PaneRegion.Main,
                    new(Label($"Recently added in {library.Library.Name}"), $"{id}-title", alias, library.Items,
                        library.Status == MediaSourceStatus.Fresh
                            ? "Nothing new in this library."
                            : "This library is unavailable right now."));
            }
        }
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        _loading = true;
        try
        {
            var data = await Inputs.ReadOverviewAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;
            (_data, _loadFailed) = (data, false);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot load media ({FailureType}).", ex.GetType().Name);
            if (version == _loadVersion)
                (_data, _loadFailed) = (null, true);
        }
        finally
        {
            if (version == _loadVersion)
                _loading = false;
        }
    }
}
