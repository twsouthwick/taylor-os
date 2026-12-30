using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Services;

namespace TayOs.Components.Panes.Appearance;

public sealed class AppearanceSection : SettingsSectionView<AppearanceSettingsTab>
{
    public override string Id => "appearance";
    public override string Title => "Appearance";
    public override string Summary => "Theme, design and display time zone";
    public override string Icon => "◐";
    public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
}

public sealed class AppearanceSettingsTab : ControlPane
{
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<AppearanceSettingsTab> Logger { get; set; } = default!;

    private IReadOnlyList<DesignStyle> _styles = [];
    private string? _saved;
    private bool _saving;
    private string? _loadError;
    private string? _saveError;
    private int _loadVersion;
    private DisplayPreferences? _display;
    private bool _savingDisplay;
    private string? _displayError;
    private int _displayVersion;

    protected override Task OnInitializedAsync()
    {
        var hasDesign = User?.Features.Get<IUserDesign>() is not null;
        var hasDisplay = User?.Features.Get<IUserDisplayPreferences>() is not null;
        if (hasDesign)
            Watch(IUserDesign.Changed, LoadAsync);
        if (hasDisplay)
            Watch(IUserDisplayPreferences.Changed, LoadDisplayAsync);
        return Task.WhenAll(hasDesign ? LoadAsync() : Task.CompletedTask, hasDisplay ? LoadDisplayAsync() : Task.CompletedTask);
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if ((_saveError ?? _loadError) is { } error)
            yield return new PaneStateControl("design-style-error", PaneRegion.Main, PaneStateKind.Notice, error,
                _saved is null ? new("Try again", Handle(LoadAsync)) : null);
        if (_displayError is { } displayError)
            yield return new PaneStateControl("display-preferences-error", PaneRegion.Main, PaneStateKind.Notice, displayError,
                _display is null ? new("Try again", Handle(LoadDisplayAsync)) : null);
        var design = _saved is { } saved ? new DesignPicker(_styles, saved, _saving, Handle<string>(SaveAsync)) : null;
        var display = _display is { } preferences ? new DisplayPreferencePickers(preferences, _savingDisplay,
            Handle<string>(theme => SaveDisplayAsync((store, ct) => store.SetThemeAsync(theme, ct))),
            Handle<string>(zone => SaveDisplayAsync((store, ct) => store.SetTimeZoneAsync(zone.Length == 0 ? null : zone, ct)))) : null;
        yield return PaneControl.For<AppearanceSettings, AppearanceModel>("appearance-settings", PaneRegion.Main, new(design, display));
    }

    private async Task LoadDisplayAsync()
    {
        var version = ++_displayVersion;
        try
        {
            if (User?.Features.Get<IUserDisplayPreferences>() is not { } store)
                return;
            var display = await store.GetAsync(Lifetime);
            if (version == _displayVersion)
            {
                if (_display is null)
                    _displayError = null;
                _display = display;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not load display preferences ({FailureType}).", ex.GetType().Name);
            if (version == _displayVersion && _display is null)
                _displayError = "Theme and display time zone are temporarily unavailable.";
        }
    }

    private async Task SaveDisplayAsync(Func<IUserDisplayPreferences, CancellationToken, Task> save)
    {
        if (_savingDisplay || User?.Features.Get<IUserDisplayPreferences>() is not { } store)
            return;
        _savingDisplay = true;
        _displayError = null;
        try
        {
            await save(store, Lifetime);
            await LoadDisplayAsync();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (UnknownDisplayPreferenceException ex)
        {
            _displayError = ex.Message;
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not save display preferences ({FailureType}).", ex.GetType().Name);
            _displayError = "Your preference could not be saved. The previous selection is still selected.";
        }
        finally
        {
            _savingDisplay = false;
        }
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            if (User is not { } user)
                return;
            var design = user.Design;
            var style = await design.GetAsync(Lifetime);
            if (version == _loadVersion)
            {
                _styles = design.Styles;
                _saved = style.Id;
                // Change tokens also fire on a poll deadline, so a reload leaves a save error for the next save attempt.
                _loadError = null;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not load the design style ({FailureType}).", ex.GetType().Name);
            if (version == _loadVersion && _saved is null)
                _loadError = "Design styles are temporarily unavailable.";
        }
    }

    private async Task SaveAsync(string styleId)
    {
        if (_saving || User is not { } user || styleId == _saved)
            return;
        _saving = true;
        _saveError = null;
        var saved = false;
        try
        {
            await user.Design.SetAsync(styleId, Lifetime);
            _saved = styleId;
            saved = true;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (UnknownDesignStyleException ex)
        {
            _saveError = ex.Message;
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not save the design style ({FailureType}).", ex.GetType().Name);
            _saveError = "Your design style could not be saved. The previous style is still selected.";
        }
        finally
        {
            _saving = false;
        }

        // A fresh load supersedes any read that started before the commit.
        if (saved)
            await LoadAsync();
    }
}

public sealed record AppearanceModel(DesignPicker? Design, DisplayPreferencePickers? Display);

public sealed record DisplayPreferencePickers(DisplayPreferences Saved, bool Saving, EventCallback<string> ChangeTheme,
    EventCallback<string> ChangeTimeZone);

/// <summary>The owner's saved style and the catalog to choose from. A failed save keeps <paramref name="Selected"/>.</summary>
public sealed record DesignPicker(IReadOnlyList<DesignStyle> Styles, string Selected, bool Saving, EventCallback<string> Change);
